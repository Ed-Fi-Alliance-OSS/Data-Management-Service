// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// Covers backend enforcement of deferred C4 creatability for flattened embedded-object
/// non-collection scopes, owned by the root table or by a collection item's table — the case the
/// separate-table decider and collection planner do not reach (scenario 12, Assessment
/// contentStandard).
/// </summary>
public abstract class FlattenedScopeCreatabilityDetectionTests
{
    private static readonly IReadOnlySet<string> RootOnlyTableScopes = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "$",
    };

    private static RequestScopeState Request(
        string scope,
        ProfileVisibilityKind visibility,
        bool creatable
    ) => new(new ScopeInstanceAddress(scope, []), visibility, creatable);

    private static StoredScopeState Stored(string scope, ProfileVisibilityKind visibility) =>
        new(new ScopeInstanceAddress(scope, []), visibility, []);

    [TestFixture]
    public class Given_New_NonCreatable_Flattened_Scope : FlattenedScopeCreatabilityDetectionTests
    {
        [Test]
        public void It_rejects_the_create()
        {
            var rejection = RelationalWriteProfileMergeSynthesizer.DetectFlattenedScopeCreatabilityRejection(
                [
                    Request("$", ProfileVisibilityKind.VisiblePresent, false),
                    Request("$.contentStandard", ProfileVisibilityKind.VisiblePresent, false),
                ],
                [Stored("$.contentStandard", ProfileVisibilityKind.VisibleAbsent)],
                RootOnlyTableScopes,
                insideCollectionItems: false
            );

            rejection.Should().NotBeNull();
            rejection!.ScopeJsonScope.Should().Be("$.contentStandard");
        }
    }

    [TestFixture]
    public class Given_New_Creatable_Flattened_Scope : FlattenedScopeCreatabilityDetectionTests
    {
        [Test]
        public void It_does_not_reject()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [Request("$.contentStandard", ProfileVisibilityKind.VisiblePresent, true)],
                    [],
                    RootOnlyTableScopes,
                    insideCollectionItems: false
                )
                .Should()
                .BeNull();
        }
    }

    [TestFixture]
    public class Given_Existing_Visible_Flattened_Scope : FlattenedScopeCreatabilityDetectionTests
    {
        [Test]
        public void It_does_not_reject_an_update()
        {
            // Non-creatable + VisiblePresent, but the stored scope already exists visibly →
            // this is an update/preserve, not a create.
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [Request("$.contentStandard", ProfileVisibilityKind.VisiblePresent, false)],
                    [Stored("$.contentStandard", ProfileVisibilityKind.VisiblePresent)],
                    RootOnlyTableScopes,
                    insideCollectionItems: false
                )
                .Should()
                .BeNull();
        }
    }

    [TestFixture]
    public class Given_Unsupplied_Flattened_Scope : FlattenedScopeCreatabilityDetectionTests
    {
        [Test]
        public void It_does_not_reject_a_visible_absent_scope()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [Request("$.contentStandard", ProfileVisibilityKind.VisibleAbsent, false)],
                    [],
                    RootOnlyTableScopes,
                    insideCollectionItems: false
                )
                .Should()
                .BeNull();
        }
    }

    [TestFixture]
    public class Given_A_Separate_Table_Scope : FlattenedScopeCreatabilityDetectionTests
    {
        [Test]
        public void It_does_not_reject_handled_by_separate_table_decider()
        {
            // The scope has its own table plan → enforced by the separate-table decider, not here.
            var tableScopes = new HashSet<string>(StringComparer.Ordinal) { "$", "$._ext.sample" };

            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [Request("$._ext.sample", ProfileVisibilityKind.VisiblePresent, false)],
                    [],
                    tableScopes,
                    insideCollectionItems: false
                )
                .Should()
                .BeNull();
        }
    }

    [TestFixture]
    public class Given_The_Root_Scope : FlattenedScopeCreatabilityDetectionTests
    {
        [Test]
        public void It_does_not_reject_root_handled_by_root_creatable_flag()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [Request("$", ProfileVisibilityKind.VisiblePresent, false)],
                    [],
                    RootOnlyTableScopes,
                    insideCollectionItems: false
                )
                .Should()
                .BeNull();
        }
    }

    /// <summary>
    /// A flattened object inside a collection item, such as the performanceLevel of a
    /// GraduationPlan requiredAssessments item, lives in the item's table. The collection planner
    /// decides only whether the item may be created, so an object a request adds to a matched
    /// item is checked here, against the stored scope of the same item.
    /// </summary>
    [TestFixture]
    public class Given_A_Flattened_Scope_Inside_A_Collection_Item : FlattenedScopeCreatabilityDetectionTests
    {
        private static readonly IReadOnlySet<string> ItemTableScopes = new HashSet<string>(
            StringComparer.Ordinal
        )
        {
            "$",
            "$.things[*]",
        };

        private static ScopeInstanceAddress PeriodOf(string thingCode) =>
            new(
                "$.things[*].period",
                [
                    new AncestorCollectionInstance(
                        "$.things[*]",
                        [new SemanticIdentityPart("$.code", JsonValue.Create(thingCode), IsPresent: true)]
                    ),
                ]
            );

        private static RequestScopeState NewPeriodOf(string thingCode) =>
            new(PeriodOf(thingCode), ProfileVisibilityKind.VisiblePresent, Creatable: false);

        [Test]
        public void It_rejects_a_non_creatable_object_the_request_adds_to_an_item()
        {
            var rejection = RelationalWriteProfileMergeSynthesizer.DetectFlattenedScopeCreatabilityRejection(
                [NewPeriodOf("A")],
                [new StoredScopeState(PeriodOf("A"), ProfileVisibilityKind.VisibleAbsent, [])],
                ItemTableScopes,
                insideCollectionItems: true
            );

            rejection.Should().NotBeNull();
            rejection!.ScopeJsonScope.Should().Be("$.things[*].period");
        }

        [Test]
        public void It_does_not_reject_an_update_of_the_object_the_same_item_stores()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [NewPeriodOf("A")],
                    [new StoredScopeState(PeriodOf("A"), ProfileVisibilityKind.VisiblePresent, [])],
                    ItemTableScopes,
                    insideCollectionItems: true
                )
                .Should()
                .BeNull();
        }

        [Test]
        public void It_rejects_the_object_when_only_another_item_stores_one()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [NewPeriodOf("A")],
                    [new StoredScopeState(PeriodOf("B"), ProfileVisibilityKind.VisiblePresent, [])],
                    ItemTableScopes,
                    insideCollectionItems: true
                )
                .Should()
                .NotBeNull();
        }

        [Test]
        public void It_leaves_an_object_inside_an_item_to_the_collection_item_check()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [NewPeriodOf("A")],
                    [],
                    ItemTableScopes,
                    insideCollectionItems: false
                )
                .Should()
                .BeNull();
        }

        [Test]
        public void It_leaves_an_object_on_the_root_row_to_the_root_row_check()
        {
            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [Request("$.contentStandard", ProfileVisibilityKind.VisiblePresent, false)],
                    [],
                    ItemTableScopes,
                    insideCollectionItems: true
                )
                .Should()
                .BeNull();
        }

        /// <summary>
        /// Core marks the object of every stored item non-creatable on an update, so each one is looked
        /// up against the stored scopes. They are read once, not once per object.
        /// </summary>
        [Test]
        public void It_reads_the_stored_scopes_once_for_every_object_an_update_keeps()
        {
            string[] thingCodes = [.. Enumerable.Range(0, 50).Select(index => $"T{index}")];
            var storedScopes = new EnumerationCountingList<StoredScopeState>([
                .. thingCodes.Select(code => new StoredScopeState(
                    PeriodOf(code),
                    ProfileVisibilityKind.VisiblePresent,
                    []
                )),
            ]);

            RelationalWriteProfileMergeSynthesizer
                .DetectFlattenedScopeCreatabilityRejection(
                    [.. thingCodes.Select(NewPeriodOf)],
                    storedScopes,
                    ItemTableScopes,
                    insideCollectionItems: true
                )
                .Should()
                .BeNull();

            storedScopes.ReadCount.Should().Be(1);
        }
    }

    /// <summary>
    /// A read-only list that counts how often it is enumerated or indexed.
    /// </summary>
    private sealed class EnumerationCountingList<T>(IReadOnlyList<T> items) : IReadOnlyList<T>
    {
        public int ReadCount { get; private set; }

        public int Count => items.Count;

        public T this[int index]
        {
            get
            {
                ReadCount++;
                return items[index];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            ReadCount++;
            return items.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
