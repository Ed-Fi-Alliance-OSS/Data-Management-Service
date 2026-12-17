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
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// Slice 5 review fix: regression coverage for parent-partitioned ancestor canonicalization
/// of document-reference natural keys. Mirrors the descriptor-side coverage in
/// <see cref="Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_descriptor_only_identity_with_one_current_row"/>'s
/// fixture set, but exercises <c>CanonicalizeAncestorDocumentReferenceParts</c> directly.
/// </summary>
internal static class AncestorDocumentReferencePartsFixtures
{
    public const string ParentsScope = DocumentReferenceBackedNestedTopologyBuilders.ParentsScope;
    public const string ParentReferenceParentIdRelativePath =
        DocumentReferenceBackedNestedTopologyBuilders.ParentReferenceParentIdRelativePath;
    public const string ParentNaturalKey = DocumentReferenceBackedNestedTopologyBuilders.ParentNaturalKey;
    public const long ResolvedParentDocumentId = 999L;
    public const long OtherResolvedParentDocumentId = 998L;
    public const string OuterScope = "$.grandparents[*]";

    public static ScopeInstanceAddress GrandparentAddress(long grandparentId) =>
        new(
            OuterScope,
            [
                new AncestorCollectionInstance(
                    OuterScope,
                    [
                        new SemanticIdentityPart(
                            "$.grandparentId",
                            JsonValue.Create(grandparentId),
                            IsPresent: true
                        ),
                    ]
                ),
            ]
        );

    public static CurrentCollectionRowSnapshot ParentRowSnapshot(
        long stableRowIdentity,
        string parentNaturalKey,
        long parentReferenceDocumentId
    )
    {
        ImmutableArray<SemanticIdentityPart> identity =
        [
            new SemanticIdentityPart(
                ParentReferenceParentIdRelativePath,
                JsonValue.Create(parentReferenceDocumentId),
                IsPresent: true
            ),
        ];

        var projected = new RelationalWriteMergedTableRow(
            ImmutableArray<FlattenedWriteValue>.Empty,
            ImmutableArray<FlattenedWriteValue>.Empty
        );

        var columnValues = new Dictionary<DbColumnName, object?>
        {
            [new DbColumnName("ParentReference_DocumentId")] = parentReferenceDocumentId,
            [new DbColumnName("ParentReference_ParentId")] = parentNaturalKey,
        };

        return new CurrentCollectionRowSnapshot(
            stableRowIdentity,
            identity,
            StoredOrdinal: 1,
            projected,
            columnValues
        );
    }

    public static IReadOnlyDictionary<
        (string JsonScope, ScopeInstanceAddress ParentAddress),
        ImmutableArray<CurrentCollectionRowSnapshot>
    > PartitionMap(
        params (
            string JsonScope,
            ScopeInstanceAddress ParentAddress,
            ImmutableArray<CurrentCollectionRowSnapshot> Rows
        )[] entries
    )
    {
        var result = new Dictionary<
            (string, ScopeInstanceAddress),
            ImmutableArray<CurrentCollectionRowSnapshot>
        >(ProfileCollectionWalker.ChildScopeAndParentComparer.Instance);
        foreach (var entry in entries)
        {
            result[(entry.JsonScope, entry.ParentAddress)] = entry.Rows;
        }
        return result;
    }
}

/// <summary>
/// Slice 5 review fix: when the same referenced document natural key appears under two
/// different parent instances (a valid nested shape), ancestor canonicalization must
/// resolve each occurrence within its own parent partition. This fixture seeds two
/// partitions sharing the same natural key and verifies canonicalization succeeds within
/// each. The two rows carry different document ids so that a scope-wide scan would find
/// them ambiguous and fail closed; rows that agree on the id would resolve either way.
/// </summary>
[TestFixture]
public class Given_CanonicalizeAncestorDocumentReferenceParts_for_same_natural_key_under_two_parent_instances
{
    private ResourceWritePlan _resourcePlan = null!;
    private TableWritePlan _parentsPlan = null!;
    private IReadOnlyList<RelationalWriteProfileMergeSynthesizer.DocumentReferenceIdentityPart> _docRefParts =
        null!;
    private FlatteningResolvedReferenceLookupSet _lookups = null!;
    private IReadOnlyDictionary<
        (string JsonScope, ScopeInstanceAddress ParentAddress),
        ImmutableArray<CurrentCollectionRowSnapshot>
    > _partitionMap = null!;
    private ScopeInstanceAddress _grandparentA = null!;
    private ScopeInstanceAddress _grandparentB = null!;
    private ImmutableArray<SemanticIdentityPart> _identity;

    [SetUp]
    public void Setup()
    {
        var (plan, parentsPlan, _) =
            DocumentReferenceBackedNestedTopologyBuilders.BuildRootParentsAndChildrenPlan();
        _resourcePlan = plan;
        _parentsPlan = parentsPlan;

        _docRefParts = RelationalWriteProfileMergeSynthesizer.ResolveDocumentReferenceIdentityParts(
            _resourcePlan,
            _parentsPlan
        );

        var resolvedRefs = DocumentReferenceBackedNestedTopologyBuilders.BuildResolvedReferenceSet(
            AncestorDocumentReferencePartsFixtures.ParentNaturalKey,
            AncestorDocumentReferencePartsFixtures.ResolvedParentDocumentId
        );
        _lookups = FlatteningResolvedReferenceLookupSet.Create(_resourcePlan, resolvedRefs);

        _grandparentA = AncestorDocumentReferencePartsFixtures.GrandparentAddress(1L);
        _grandparentB = AncestorDocumentReferencePartsFixtures.GrandparentAddress(2L);

        // Two parent rows in two partitions, sharing the same natural key but carrying
        // different backend document ids. A scope-wide scan would see both and report
        // ambiguity; the fix requires the canonicalization to consult only the partition
        // belonging to the target parent address, which each test observes through the id.
        var rowInA = AncestorDocumentReferencePartsFixtures.ParentRowSnapshot(
            stableRowIdentity: 100L,
            AncestorDocumentReferencePartsFixtures.ParentNaturalKey,
            AncestorDocumentReferencePartsFixtures.ResolvedParentDocumentId
        );
        var rowInB = AncestorDocumentReferencePartsFixtures.ParentRowSnapshot(
            stableRowIdentity: 200L,
            AncestorDocumentReferencePartsFixtures.ParentNaturalKey,
            AncestorDocumentReferencePartsFixtures.OtherResolvedParentDocumentId
        );

        _partitionMap = AncestorDocumentReferencePartsFixtures.PartitionMap(
            (AncestorDocumentReferencePartsFixtures.ParentsScope, _grandparentA, [rowInA]),
            (AncestorDocumentReferencePartsFixtures.ParentsScope, _grandparentB, [rowInB])
        );

        // The Core-emitted ancestor identity carries the natural-key form; canonicalization
        // must rewrite it to the resolved backend document id (Int64).
        _identity =
        [
            new SemanticIdentityPart(
                AncestorDocumentReferencePartsFixtures.ParentReferenceParentIdRelativePath,
                JsonValue.Create(AncestorDocumentReferencePartsFixtures.ParentNaturalKey),
                IsPresent: true
            ),
        ];
    }

    [Test]
    public void It_resolves_the_natural_key_within_partition_A()
    {
        var result = RelationalWriteProfileMergeSynthesizer.CanonicalizeAncestorDocumentReferenceParts(
            _identity,
            _parentsPlan,
            _docRefParts,
            AncestorDocumentReferencePartsFixtures.ParentsScope,
            _lookups,
            canonicalTargetParentAddress: _grandparentA,
            currentRowsByJsonScopeAndParent: _partitionMap,
            ancestorRequestOrdinalPath: default,
            hasRequestOrdinalPath: false,
            storedRowPositions: VisibleStoredRowPositions.Empty,
            rawTargetParentAddress: _grandparentA
        );

        result[0]
            .Value!.GetValue<long>()
            .Should()
            .Be(
                AncestorDocumentReferencePartsFixtures.ResolvedParentDocumentId,
                "the partition for grandparent A holds exactly one matching row; "
                    + "without partition narrowing the scope-wide scan would fail closed "
                    + "even though the per-partition lookup is unambiguous"
            );
    }

    [Test]
    public void It_resolves_the_natural_key_within_partition_B()
    {
        var result = RelationalWriteProfileMergeSynthesizer.CanonicalizeAncestorDocumentReferenceParts(
            _identity,
            _parentsPlan,
            _docRefParts,
            AncestorDocumentReferencePartsFixtures.ParentsScope,
            _lookups,
            canonicalTargetParentAddress: _grandparentB,
            currentRowsByJsonScopeAndParent: _partitionMap,
            ancestorRequestOrdinalPath: default,
            hasRequestOrdinalPath: false,
            storedRowPositions: VisibleStoredRowPositions.Empty,
            rawTargetParentAddress: _grandparentB
        );

        result[0]
            .Value!.GetValue<long>()
            .Should()
            .Be(
                AncestorDocumentReferencePartsFixtures.OtherResolvedParentDocumentId,
                "the partition for grandparent B is independent of grandparent A; "
                    + "both partitions resolve their own copy of the same natural key"
            );
    }

    [Test]
    public void It_fails_closed_when_target_partition_has_no_entry_and_request_cache_misses()
    {
        var unknownPartition = AncestorDocumentReferencePartsFixtures.GrandparentAddress(99L);

        var act = () =>
            RelationalWriteProfileMergeSynthesizer.CanonicalizeAncestorDocumentReferenceParts(
                _identity,
                _parentsPlan,
                _docRefParts,
                AncestorDocumentReferencePartsFixtures.ParentsScope,
                _lookups,
                canonicalTargetParentAddress: unknownPartition,
                currentRowsByJsonScopeAndParent: _partitionMap,
                ancestorRequestOrdinalPath: default,
                hasRequestOrdinalPath: false,
                storedRowPositions: VisibleStoredRowPositions.Empty,
                rawTargetParentAddress: unknownPartition
            );

        act.Should()
            .Throw<InvalidOperationException>(
                "with no partition entry and no request-side ordinal path to consult the "
                    + "reference cache, the helper preserves the Slice 4 fail-closed shape"
            )
            .WithMessage("*target parent partition*");
    }
}

/// <summary>
/// Sibling rows in one parent partition carry the same reference natural key and differ only in
/// <c>code</c>, so the natural key matches every current row. Each current row carries the
/// referenced document id in <c>currentDocumentIds</c>, in stored order.
/// <para>DMS-1753: when the matching rows agree on the id, it resolves the ancestor. DMS-1742
/// review fix: when they disagree, the match is ambiguous, and the helper pairs the ancestor
/// with the current row at its visible stored position, but only when the partition's visible
/// stored and current row counts agree. Real rows that share a natural key reference one
/// document, so the differing ids let these tests observe which row the pairing chose.</para>
/// </summary>
public abstract class CanonicalizeAncestorDocumentReferencePartsForSharedNaturalKeySiblings
{
    private static readonly ScopeInstanceAddress _rootAddress = new("$", []);

    protected static ImmutableArray<SemanticIdentityPart> Canonicalize(
        long[] currentDocumentIds,
        string code,
        params string[] visibleStoredCodes
    )
    {
        var (plan, _, parentsPlan, _) = SharedReferenceSiblings.BuildPlan();
        var partitionMap = AncestorDocumentReferencePartsFixtures.PartitionMap(
            (
                SharedReferenceSiblings.ParentsScope,
                _rootAddress,
                [
                    .. currentDocumentIds.Select(
                        (documentId, index) =>
                            AncestorDocumentReferencePartsFixtures.ParentRowSnapshot(
                                100L * (index + 1),
                                AncestorDocumentReferencePartsFixtures.ParentNaturalKey,
                                documentId
                            )
                    ),
                ]
            )
        );
        var identity = SharedReferenceSiblings.Identity(code);

        return RelationalWriteProfileMergeSynthesizer.CanonicalizeAncestorDocumentReferenceParts(
            identity,
            parentsPlan,
            RelationalWriteProfileMergeSynthesizer.ResolveDocumentReferenceIdentityParts(plan, parentsPlan),
            SharedReferenceSiblings.ParentsScope,
            FlatteningResolvedReferenceLookupSet.Create(plan, ResolvedReferenceSets.Create()),
            canonicalTargetParentAddress: _rootAddress,
            currentRowsByJsonScopeAndParent: partitionMap,
            ancestorRequestOrdinalPath: default,
            hasRequestOrdinalPath: false,
            storedRowPositions: new VisibleStoredRowPositions([
                .. visibleStoredCodes.Select(SharedReferenceSiblings.StoredRow),
            ]),
            rawTargetParentAddress: _rootAddress
        );
    }
}

/// <summary>
/// Both siblings are visible and their current rows disagree on the referenced document id, so
/// the helper pairs each with the current row at its stored position.
/// </summary>
[TestFixture]
public class Given_CanonicalizeAncestorDocumentReferenceParts_for_shared_natural_key_siblings_that_are_all_visible
    : CanonicalizeAncestorDocumentReferencePartsForSharedNaturalKeySiblings
{
    [Test]
    public void It_pairs_the_second_sibling_with_the_second_current_row() =>
        Canonicalize([901L, 902L], "B", "A", "B")[0].Value!.GetValue<long>().Should().Be(902L);

    [Test]
    public void It_keeps_the_other_semantic_identity_member() =>
        Canonicalize([901L, 902L], "B", "A", "B")[1].Value!.GetValue<string>().Should().Be("B");
}

/// <summary>
/// The current rows disagree on the referenced document id, and the hidden sibling rules out
/// positional pairing.
/// </summary>
[TestFixture]
public class Given_CanonicalizeAncestorDocumentReferenceParts_for_shared_natural_key_siblings_with_a_hidden_sibling
    : CanonicalizeAncestorDocumentReferencePartsForSharedNaturalKeySiblings
{
    [Test]
    public void It_fails_closed_because_positions_do_not_correspond()
    {
        var act = () => Canonicalize([901L, 902L], "A", "A");

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*count-equal positional pairing cannot resolve*");
    }
}

/// <summary>
/// DMS-1753: siblings A and B are visible and hidden sibling H sits between them. All three
/// reference the same document, so their current rows agree on its id, which resolves each
/// visible sibling even though the hidden sibling rules out positional pairing.
/// </summary>
[TestFixture]
public class Given_CanonicalizeAncestorDocumentReferenceParts_for_shared_natural_key_siblings_referencing_one_document_beside_a_hidden_sibling
    : CanonicalizeAncestorDocumentReferencePartsForSharedNaturalKeySiblings
{
    [Test]
    public void It_resolves_the_first_sibling_to_the_shared_document_id() =>
        Canonicalize([901L, 901L, 901L], "A", "A", "B")[0].Value!.GetValue<long>().Should().Be(901L);

    [Test]
    public void It_resolves_the_second_sibling_to_the_shared_document_id() =>
        Canonicalize([901L, 901L, 901L], "B", "A", "B")[0].Value!.GetValue<long>().Should().Be(901L);
}

/// <summary>
/// DMS-1753: siblings A and B are visible beside a hidden sibling, and the first two current rows
/// agree on the referenced document id but the last row carries another. The rows do not all
/// agree, and the hidden sibling rules out positional pairing, so the helper fails closed.
/// </summary>
[TestFixture]
public class Given_CanonicalizeAncestorDocumentReferenceParts_for_shared_natural_key_siblings_whose_last_current_row_carries_another_document_id
    : CanonicalizeAncestorDocumentReferencePartsForSharedNaturalKeySiblings
{
    [Test]
    public void It_fails_closed()
    {
        var act = () => Canonicalize([901L, 901L, 902L], "A", "A", "B");

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*count-equal positional pairing cannot resolve*");
    }
}
