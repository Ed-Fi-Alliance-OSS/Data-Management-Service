// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

internal static class AncestorDescriptorIdFixtures
{
    public const string AncestorScope = "$.zones[*]";

    public static ScopeInstanceAddress RootParent =>
        new("$", ImmutableArray<AncestorCollectionInstance>.Empty);

    public static CurrentCollectionRowSnapshot Snapshot(
        long stableRowIdentity,
        params (string RelativePath, JsonNode? Value)[] identityParts
    )
    {
        var parts = identityParts
            .Select(p => new SemanticIdentityPart(p.RelativePath, p.Value, IsPresent: true))
            .ToImmutableArray();
        var projected = new RelationalWriteMergedTableRow(
            ImmutableArray<FlattenedWriteValue>.Empty,
            ImmutableArray<FlattenedWriteValue>.Empty
        );
        return new CurrentCollectionRowSnapshot(
            stableRowIdentity,
            parts,
            StoredOrdinal: 1,
            projected,
            new Dictionary<DbColumnName, object?>()
        );
    }

    public static ImmutableArray<SemanticIdentityPart> Identity(
        params (string RelativePath, JsonNode? Value)[] parts
    ) =>
        parts
            .Select(p => new SemanticIdentityPart(p.RelativePath, p.Value, IsPresent: true))
            .ToImmutableArray();

    public static VisibleStoredCollectionRow StoredRow(
        ScopeInstanceAddress parentAddress,
        params (string RelativePath, JsonNode? Value)[] identityParts
    ) =>
        new(
            new CollectionRowAddress(AncestorScope, parentAddress, Identity(identityParts)),
            ImmutableArray<string>.Empty
        );

    public static ScopeInstanceAddress NestedParent(string outerScope, long outerId) =>
        new(
            outerScope,
            [
                new AncestorCollectionInstance(
                    outerScope,
                    [new SemanticIdentityPart("$.outerId", JsonValue.Create(outerId), IsPresent: true)]
                ),
            ]
        );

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

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_descriptor_only_identity_with_one_current_row
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
        );
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 1L,
                ("$.zoneDescriptor", JsonValue.Create(7777))
            ),
        ];
        ImmutableArray<VisibleStoredCollectionRow> storedRows =
        [
            AncestorDescriptorIdFixtures.StoredRow(
                AncestorDescriptorIdFixtures.RootParent,
                ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
            ),
        ];
        var partitionMap = AncestorDescriptorIdFixtures.PartitionMap(
            (AncestorDescriptorIdFixtures.AncestorScope, AncestorDescriptorIdFixtures.RootParent, currentRows)
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [0],
            descriptorIdx: 0,
            currentRows,
            new VisibleStoredRowPositions(storedRows),
            rawTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            canonicalTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: partitionMap
        );
    }

    [Test]
    public void It_returns_the_descriptor_id_via_count_equal_positional_fallback() =>
        _result.Should().Be(7777);
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_descriptor_only_identity_with_no_current_rows
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [0],
            descriptorIdx: 0,
            currentRows: ImmutableArray<CurrentCollectionRowSnapshot>.Empty,
            storedRowPositions: VisibleStoredRowPositions.Empty,
            rawTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            canonicalTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: AncestorDescriptorIdFixtures.PartitionMap()
        );
    }

    [Test]
    public void It_returns_null() => _result.Should().BeNull();
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_descriptor_only_identity_with_multiple_count_equal_rows
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Rural"))
        );
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 1L,
                ("$.zoneDescriptor", JsonValue.Create(7777))
            ),
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 2L,
                ("$.zoneDescriptor", JsonValue.Create(8888))
            ),
        ];
        ImmutableArray<VisibleStoredCollectionRow> storedRows =
        [
            AncestorDescriptorIdFixtures.StoredRow(
                AncestorDescriptorIdFixtures.RootParent,
                ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
            ),
            AncestorDescriptorIdFixtures.StoredRow(
                AncestorDescriptorIdFixtures.RootParent,
                ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Rural"))
            ),
        ];
        var partitionMap = AncestorDescriptorIdFixtures.PartitionMap(
            (AncestorDescriptorIdFixtures.AncestorScope, AncestorDescriptorIdFixtures.RootParent, currentRows)
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [0],
            descriptorIdx: 0,
            currentRows,
            new VisibleStoredRowPositions(storedRows),
            rawTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            canonicalTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: partitionMap
        );
    }

    [Test]
    public void It_resolves_the_second_row_positionally_to_the_canonical_id() => _result.Should().Be(8888);
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_when_stored_count_diverges_from_current_count
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
        );
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 1L,
                ("$.zoneDescriptor", JsonValue.Create(7777))
            ),
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 2L,
                ("$.zoneDescriptor", JsonValue.Create(8888))
            ),
        ];
        ImmutableArray<VisibleStoredCollectionRow> storedRows =
        [
            AncestorDescriptorIdFixtures.StoredRow(
                AncestorDescriptorIdFixtures.RootParent,
                ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
            ),
        ];
        var partitionMap = AncestorDescriptorIdFixtures.PartitionMap(
            (AncestorDescriptorIdFixtures.AncestorScope, AncestorDescriptorIdFixtures.RootParent, currentRows)
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [0],
            descriptorIdx: 0,
            currentRows,
            new VisibleStoredRowPositions(storedRows),
            rawTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            canonicalTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: partitionMap
        );
    }

    [Test]
    public void It_returns_null_so_caller_fails_closed_per_design() => _result.Should().BeNull();
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_descriptor_only_identity_in_two_partitions_with_partition_map
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        const string outerScope = "$.outer[*]";
        var partitionA = AncestorDescriptorIdFixtures.NestedParent(outerScope, 1L);
        var partitionB = AncestorDescriptorIdFixtures.NestedParent(outerScope, 2L);

        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Rural"))
        );
        ImmutableArray<CurrentCollectionRowSnapshot> partitionACurrent =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 11L,
                ("$.zoneDescriptor", JsonValue.Create(1111))
            ),
        ];
        ImmutableArray<CurrentCollectionRowSnapshot> partitionBCurrent =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 22L,
                ("$.zoneDescriptor", JsonValue.Create(2222))
            ),
        ];
        ImmutableArray<CurrentCollectionRowSnapshot> scopeWideCurrent =
        [
            .. partitionACurrent,
            .. partitionBCurrent,
        ];
        ImmutableArray<VisibleStoredCollectionRow> storedRows =
        [
            AncestorDescriptorIdFixtures.StoredRow(
                partitionA,
                ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Urban"))
            ),
            AncestorDescriptorIdFixtures.StoredRow(
                partitionB,
                ("$.zoneDescriptor", JsonValue.Create("uri://example.org/Zone#Rural"))
            ),
        ];
        var partitionMap = AncestorDescriptorIdFixtures.PartitionMap(
            (AncestorDescriptorIdFixtures.AncestorScope, partitionA, partitionACurrent),
            (AncestorDescriptorIdFixtures.AncestorScope, partitionB, partitionBCurrent)
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [0],
            descriptorIdx: 0,
            scopeWideCurrent,
            new VisibleStoredRowPositions(storedRows),
            rawTargetParentAddress: partitionB,
            canonicalTargetParentAddress: partitionB,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: partitionMap
        );
    }

    [Test]
    public void It_resolves_via_target_partition_positional_pairing() => _result.Should().Be(2222);
}

/// <summary>
/// The same raw descriptor URI is stored under two parents at different positions: first under
/// parent A and second under parent B. Positional pairing must locate the URI among the stored
/// rows under the target raw parent B, not at its first position in the scope.
/// </summary>
[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_a_uri_stored_under_two_parents_at_different_positions
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        const string outerScope = "$.outer[*]";
        const string urban = "uri://example.org/Zone#Urban";
        const string rural = "uri://example.org/Zone#Rural";
        var partitionA = AncestorDescriptorIdFixtures.NestedParent(outerScope, 1L);
        var partitionB = AncestorDescriptorIdFixtures.NestedParent(outerScope, 2L);

        ImmutableArray<CurrentCollectionRowSnapshot> partitionACurrent =
        [
            AncestorDescriptorIdFixtures.Snapshot(11L, ("$.zoneDescriptor", JsonValue.Create(1111))),
            AncestorDescriptorIdFixtures.Snapshot(12L, ("$.zoneDescriptor", JsonValue.Create(1112))),
        ];
        ImmutableArray<CurrentCollectionRowSnapshot> partitionBCurrent =
        [
            AncestorDescriptorIdFixtures.Snapshot(21L, ("$.zoneDescriptor", JsonValue.Create(2221))),
            AncestorDescriptorIdFixtures.Snapshot(22L, ("$.zoneDescriptor", JsonValue.Create(2222))),
        ];
        ImmutableArray<VisibleStoredCollectionRow> storedRows =
        [
            AncestorDescriptorIdFixtures.StoredRow(partitionA, ("$.zoneDescriptor", JsonValue.Create(rural))),
            AncestorDescriptorIdFixtures.StoredRow(partitionA, ("$.zoneDescriptor", JsonValue.Create(urban))),
            AncestorDescriptorIdFixtures.StoredRow(partitionB, ("$.zoneDescriptor", JsonValue.Create(urban))),
            AncestorDescriptorIdFixtures.StoredRow(partitionB, ("$.zoneDescriptor", JsonValue.Create(rural))),
        ];

        var identity = AncestorDescriptorIdFixtures.Identity(("$.zoneDescriptor", JsonValue.Create(rural)));
        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [0],
            descriptorIdx: 0,
            [.. partitionACurrent, .. partitionBCurrent],
            new VisibleStoredRowPositions(storedRows),
            rawTargetParentAddress: partitionB,
            canonicalTargetParentAddress: partitionB,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: AncestorDescriptorIdFixtures.PartitionMap(
                (AncestorDescriptorIdFixtures.AncestorScope, partitionA, partitionACurrent),
                (AncestorDescriptorIdFixtures.AncestorScope, partitionB, partitionBCurrent)
            )
        );
    }

    [Test]
    public void It_pairs_with_the_current_row_at_the_uris_position_under_the_target_parent() =>
        _result.Should().Be(2222);
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_mixed_identity_with_unique_scalar_match
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.programId", JsonValue.Create("ProgA")),
            ("$.programTypeDescriptor", JsonValue.Create("uri://example.org/ProgramType#Reg"))
        );
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 1L,
                ("$.programId", JsonValue.Create("ProgA")),
                ("$.programTypeDescriptor", JsonValue.Create(4242))
            ),
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 2L,
                ("$.programId", JsonValue.Create("ProgB")),
                ("$.programTypeDescriptor", JsonValue.Create(5252))
            ),
        ];
        var partitionMap = AncestorDescriptorIdFixtures.PartitionMap(
            (AncestorDescriptorIdFixtures.AncestorScope, AncestorDescriptorIdFixtures.RootParent, currentRows)
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [1],
            descriptorIdx: 1,
            currentRows,
            storedRowPositions: VisibleStoredRowPositions.Empty,
            rawTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            canonicalTargetParentAddress: AncestorDescriptorIdFixtures.RootParent,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: partitionMap
        );
    }

    [Test]
    public void It_returns_the_descriptor_id_from_the_uniquely_matched_row() => _result.Should().Be(4242);
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_for_mixed_identity_with_partition_scoped_scalar_match
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        const string outerScope = "$.outer[*]";
        var partitionA = AncestorDescriptorIdFixtures.NestedParent(outerScope, 1L);
        var partitionB = AncestorDescriptorIdFixtures.NestedParent(outerScope, 2L);

        // Identity targets partition B, where code "A" uniquely identifies a row.
        // Scope-wide there are TWO rows with code "A" (one per partition); a non-partitioned
        // scalar match would see the duplicate and fail. Per-partition scalar match looks
        // only inside partition B and resolves uniquely.
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.code", JsonValue.Create("A")),
            ("$.kindDescriptor", JsonValue.Create("uri://example.org/Kind#Alpha"))
        );

        ImmutableArray<CurrentCollectionRowSnapshot> partitionACurrent =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 11L,
                ("$.code", JsonValue.Create("A")),
                ("$.kindDescriptor", JsonValue.Create(101))
            ),
        ];
        ImmutableArray<CurrentCollectionRowSnapshot> partitionBCurrent =
        [
            AncestorDescriptorIdFixtures.Snapshot(
                stableRowIdentity: 22L,
                ("$.code", JsonValue.Create("A")),
                ("$.kindDescriptor", JsonValue.Create(202))
            ),
        ];
        ImmutableArray<CurrentCollectionRowSnapshot> scopeWideCurrent =
        [
            .. partitionACurrent,
            .. partitionBCurrent,
        ];

        var partitionMap = AncestorDescriptorIdFixtures.PartitionMap(
            (AncestorDescriptorIdFixtures.AncestorScope, partitionA, partitionACurrent),
            (AncestorDescriptorIdFixtures.AncestorScope, partitionB, partitionBCurrent)
        );

        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            rawIdentity: identity,
            descriptorIndices: [1],
            descriptorIdx: 1,
            scopeWideCurrent,
            storedRowPositions: VisibleStoredRowPositions.Empty,
            rawTargetParentAddress: partitionB,
            canonicalTargetParentAddress: partitionB,
            ancestorJsonScope: AncestorDescriptorIdFixtures.AncestorScope,
            currentRowsByJsonScopeAndParent: partitionMap
        );
    }

    [Test]
    public void It_returns_the_descriptor_id_from_the_target_partition() => _result.Should().Be(202);
}

[TestFixture]
public class Given_TryResolveAncestorDescriptorIdFromCurrentRows_with_a_wide_document_key_in_the_descriptor_slot
{
    private int? _result;

    [SetUp]
    public void Setup()
    {
        var identity = AncestorDescriptorIdFixtures.Identity(
            ("$.kindDescriptor", JsonValue.Create("uri://Example.org/Kind#Value"))
        );
        ImmutableArray<CurrentCollectionRowSnapshot> currentRows =
        [
            AncestorDescriptorIdFixtures.Snapshot(1L, ("$.kindDescriptor", JsonValue.Create(5000000042L))),
        ];
        var parent = AncestorDescriptorIdFixtures.RootParent;
        _result = RelationalWriteProfileMergeSynthesizer.TryResolveAncestorDescriptorIdFromCurrentRows(
            identity,
            identity,
            [0],
            0,
            currentRows,
            new VisibleStoredRowPositions([
                AncestorDescriptorIdFixtures.StoredRow(parent, ("$.kindDescriptor", identity[0].Value)),
            ]),
            parent,
            parent,
            AncestorDescriptorIdFixtures.AncestorScope,
            AncestorDescriptorIdFixtures.PartitionMap(
                (AncestorDescriptorIdFixtures.AncestorScope, parent, currentRows)
            )
        );
    }

    [Test]
    public void It_rejects_the_wide_value_without_narrowing() => _result.Should().BeNull();
}
