// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Tests.Unit.Profile.ProfileTestDoubles;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// A profiled write to an existing document flattens the shaped request, which lacks the
/// extension members the profile hides, and then merges it with the stored rows. The extension
/// row unifies a required localFiscalYear with an optional reportingFiscalYear, so its canonical
/// column is not nullable. The flattener leaves a null canonical value on the extension row to
/// the merge, which takes the hidden value from a stored row and checks a new row itself.
/// </summary>
public abstract class ProfileExtensionHiddenKeyUnificationTests
{
    private const long DocumentId = 345L;
    private const string ExtensionScope = "$._ext.sample";

    private protected TableWritePlan ExtensionPlan { get; private set; } = null!;
    private protected int CanonicalIndex { get; private set; }
    private protected int PresenceIndex { get; private set; }
    private protected int NoteIndex { get; private set; }

    private protected static object?[] RowValues(RelationalWriteMergedTableRow row) =>
        [.. row.Values.Select(value => ((FlattenedWriteValue.Literal)value).Value)];

    /// <summary>
    /// Flattens <paramref name="body"/> as the merge orchestrator does for a profiled write, then
    /// merges it. For an existing document, the stored rows are a root row and, when
    /// <paramref name="storedExtensionRow"/> is given, an extension row in column order:
    /// DocumentId, canonical, reportingFiscalYear alias and presence, localFiscalYear alias, Note.
    /// </summary>
    private protected ProfileMergeOutcome FlattenAndMerge(
        JsonObject body,
        RequestScopeState extensionRequestScope,
        StoredScopeState? extensionStoredScope,
        object?[]? storedExtensionRow,
        bool documentExists = true
    )
    {
        var (keyUnifiedPlan, canonicalIndex, presenceIndices) =
            BuildRootPlusRootExtensionPlanWithKeyUnification(
                [
                    new KeyUnificationMemberSpec(
                        "$.reportingFiscalYear",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: true
                    ),
                    new KeyUnificationMemberSpec(
                        "$.localFiscalYear",
                        KeyUnificationMemberSourceKind.Scalar,
                        PresenceSynthetic: false
                    ),
                ],
                canonicalIsNullable: false
            );
        CanonicalIndex = canonicalIndex;
        PresenceIndex = presenceIndices["$.reportingFiscalYear"];

        // Bindings: DocumentId, canonical, reportingFiscalYear presence, then the two member
        // values, which production does not bind and are dropped. localFiscalYear, listed last,
        // has no presence binding, so the indices of the first three do not change.
        var doubleExtensionPlan = keyUnifiedPlan.TablePlansInDependencyOrder[1];
        var noteColumn = new DbColumnModel(
            ColumnName: new DbColumnName("Note"),
            Kind: ColumnKind.Scalar,
            ScalarType: new RelationalScalarType(ScalarKind.String, 30),
            IsNullable: true,
            SourceJsonPath: null,
            TargetResource: null
        );
        ExtensionPlan = doubleExtensionPlan with
        {
            TableModel = doubleExtensionPlan.TableModel with
            {
                Columns = [.. doubleExtensionPlan.TableModel.Columns, noteColumn],
            },
            ColumnBindings =
            [
                .. doubleExtensionPlan.ColumnBindings.Where(binding =>
                    binding.Source is not WriteValueSource.Scalar
                ),
                new WriteColumnBinding(
                    noteColumn,
                    new WriteValueSource.Scalar(
                        new JsonPathExpression("$.note", [new JsonPathSegment.Property("note")]),
                        new RelationalScalarType(ScalarKind.String, 30)
                    ),
                    "Note"
                ),
            ],
        };
        NoteIndex = ExtensionPlan.ColumnBindings.Length - 1;
        var plan = new ResourceWritePlan(
            keyUnifiedPlan.Model,
            [keyUnifiedPlan.TablePlansInDependencyOrder[0], ExtensionPlan]
        );

        var request = CreateRequest(body, true, RequestVisiblePresentScope("$"), extensionRequestScope);
        if (!documentExists)
        {
            return FlattenAndMerge(plan, body, request, context: null, currentState: null);
        }

        var context = extensionStoredScope is null
            ? CreateContext(request, new JsonObject(), StoredVisiblePresentScope("$"))
            : CreateContext(request, new JsonObject(), StoredVisiblePresentScope("$"), extensionStoredScope);
        var currentState = BuildCurrentStateWithRootAndExtensionRow(
            plan,
            rootRowValues: ["Ada"],
            extensionRowValues: storedExtensionRow
        );
        return FlattenAndMerge(plan, body, request, context, currentState);
    }

    /// <summary>
    /// Flattens <paramref name="body"/> with the flags the merge orchestrator sets for a profiled
    /// write, which depend only on whether the document exists, then merges it.
    /// </summary>
    private protected static ProfileMergeOutcome FlattenAndMerge(
        ResourceWritePlan plan,
        JsonNode body,
        ProfileAppliedWriteRequest request,
        ProfileAppliedWriteContext? context,
        RelationalWriteCurrentState? currentState
    )
    {
        var documentUuid = new DocumentUuid(Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"));
        var flattened = new RelationalWriteFlattener().Flatten(
            new FlatteningInput(
                currentState is null ? RelationalWriteOperationKind.Post : RelationalWriteOperationKind.Put,
                currentState is null
                    ? new RelationalWriteTargetContext.CreateNew(documentUuid)
                    : new RelationalWriteTargetContext.ExistingDocument(DocumentId, documentUuid),
                plan,
                body,
                EmptyResolvedReferenceSet(),
                emitEmptyExtensionBuffers: true,
                deferRootNonNullableKeyUnificationCheck: currentState is not null,
                deferExtensionNonNullableKeyUnificationCheck: true
            )
        );

        return BuildProfileSynthesizer()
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
                        [ExtensionScope] = new HashSet<string> { "localFiscalYear" },
                    },
                }
            );
    }

    private protected static JsonObject BodyWithNote(string note) =>
        new()
        {
            ["firstName"] = "Ada",
            ["_ext"] = new JsonObject { ["sample"] = new JsonObject { ["note"] = note } },
        };

    /// <summary>
    /// The profile hides both fiscal years of a stored extension row, and the request changes only
    /// its note.
    /// </summary>
    [TestFixture]
    public class Given_A_Profile_That_Hides_The_Key_Unified_Members_Of_A_Stored_Extension_Row
        : ProfileExtensionHiddenKeyUnificationTests
    {
        private RelationalWriteMergedTableState _extension = null!;

        [SetUp]
        public void Setup()
        {
            var outcome = FlattenAndMerge(
                BodyWithNote("New"),
                RequestVisiblePresentScope(ExtensionScope, creatable: false),
                StoredVisiblePresentScope(ExtensionScope, "localFiscalYear", "reportingFiscalYear"),
                storedExtensionRow: [DocumentId, 2026, 2026, true, 2026, "Old"]
            );
            _extension = UnwrapMergeResult(outcome)
                .TablesInDependencyOrder.Single(state =>
                    state.TableWritePlan.TableModel.Table.Equals(ExtensionPlan.TableModel.Table)
                );
        }

        [Test]
        public void It_updates_the_stored_extension_row()
        {
            _extension.CurrentRows.Should().ContainSingle();
            _extension.MergedRows.Should().ContainSingle();
            RowValues(_extension.MergedRows[0])[NoteIndex].Should().Be("New");
        }

        [Test]
        public void It_keeps_the_stored_canonical_value_and_presence()
        {
            var merged = RowValues(_extension.MergedRows[0]);
            merged[CanonicalIndex].Should().Be(2026);
            merged[PresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The profile shows both fiscal years of a stored extension row, but the request sends only
    /// its note.
    /// </summary>
    [TestFixture]
    public class Given_A_Stored_Extension_Row_Whose_Visible_Key_Unified_Members_The_Request_Omits
        : ProfileExtensionHiddenKeyUnificationTests
    {
        [Test]
        public void It_rejects_the_null_canonical_value_of_the_final_row()
        {
            var act = () =>
                FlattenAndMerge(
                    BodyWithNote("New"),
                    RequestVisiblePresentScope(ExtensionScope, creatable: true),
                    StoredVisiblePresentScope(ExtensionScope),
                    storedExtensionRow: [DocumentId, 2026, 2026, true, 2026, "Old"]
                );

            act.Should()
                .Throw<InvalidOperationException>()
                .WithMessage("*'KU_Canonical'*is not nullable but resolved to null*");
        }
    }

    /// <summary>
    /// The profile shows both fiscal years and lets the request create the extension row, but the
    /// request sends only its note, for an existing or a new document.
    /// </summary>
    [TestFixture(true)]
    [TestFixture(false)]
    public class Given_A_New_Extension_Row_Without_A_Canonical_Value(bool documentExists)
        : ProfileExtensionHiddenKeyUnificationTests
    {
        [Test]
        public void It_rejects_the_null_canonical_value()
        {
            var act = () =>
                FlattenAndMerge(
                    BodyWithNote("New"),
                    RequestVisiblePresentScope(ExtensionScope, creatable: true),
                    extensionStoredScope: null,
                    storedExtensionRow: null,
                    documentExists
                );

            act.Should()
                .Throw<InvalidOperationException>()
                .WithMessage("*'KU_Canonical'*is not nullable but resolved to null*");
        }
    }

    /// <summary>
    /// The profile hides both fiscal years, so it cannot create the extension row, and the request
    /// sends a note for an extension row the document does not store.
    /// </summary>
    [TestFixture]
    public class Given_A_New_Extension_Row_The_Profile_Cannot_Create
        : ProfileExtensionHiddenKeyUnificationTests
    {
        [Test]
        public void It_rejects_the_extension_row_as_not_creatable()
        {
            var outcome = FlattenAndMerge(
                BodyWithNote("New"),
                RequestVisiblePresentScope(ExtensionScope, creatable: false),
                extensionStoredScope: null,
                storedExtensionRow: null
            );

            outcome.CreatabilityRejection.Should().NotBeNull();
            outcome.CreatabilityRejection!.ScopeJsonScope.Should().Be(ExtensionScope);
        }
    }

    /// <summary>
    /// A request creating a document sends a new collection item whose aligned extension unifies a
    /// required fiscalYear that the profile hides. Core then marks the item, but not the root, as
    /// not creatable and leaves the refusal to the merge.
    /// </summary>
    [TestFixture]
    public class Given_A_New_Document_With_A_Collection_Item_Whose_Extension_The_Profile_Cannot_Create
        : ProfileExtensionHiddenKeyUnificationTests
    {
        private const string ParentsScope = "$.parents[*]";

        [Test]
        public void It_rejects_the_collection_item_as_not_creatable()
        {
            var basePlan = BuildCollectionWithAlignedExtensionAndInlinedDescendantPlan();
            var plan = new ResourceWritePlan(
                basePlan.Model,
                [
                    basePlan.TablePlansInDependencyOrder[0],
                    basePlan.TablePlansInDependencyOrder[1],
                    WithRequiredKeyUnifiedFiscalYear(basePlan.TablePlansInDependencyOrder[2]),
                ]
            );
            var body = new JsonObject
            {
                ["parents"] = new JsonArray(
                    new JsonObject
                    {
                        ["identityField0"] = "A",
                        ["_ext"] = new JsonObject
                        {
                            ["aligned"] = new JsonObject { ["favoriteColor"] = "Purple" },
                        },
                    }
                ),
            };
            // The flattener names an identity part by its path relative to the collection scope.
            ImmutableArray<SemanticIdentityPart> identity =
            [
                new SemanticIdentityPart("identityField0", JsonValue.Create("A"), IsPresent: true),
            ];
            var request = new ProfileAppliedWriteRequest(
                body,
                RootResourceCreatable: true,
                [
                    RequestVisiblePresentScope("$"),
                    RequestVisiblePresentScopeWithAncestors(
                        "$.parents[*]._ext.aligned",
                        ParentsScope,
                        identity,
                        creatable: false
                    ),
                ],
                [
                    new VisibleRequestCollectionItem(
                        new CollectionRowAddress(ParentsScope, new ScopeInstanceAddress("$", []), identity),
                        Creatable: false,
                        "$.parents[0]"
                    ),
                ]
            );

            var outcome = FlattenAndMerge(plan, body, request, context: null, currentState: null);

            outcome.CreatabilityRejection.Should().NotBeNull();
            outcome.CreatabilityRejection!.ScopeJsonScope.Should().Be(ParentsScope);
        }
    }
}
