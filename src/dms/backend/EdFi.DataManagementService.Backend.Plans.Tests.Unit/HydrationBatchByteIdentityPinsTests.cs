// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

/// <summary>
/// Characterization guards: the SHA-256 of every hydration batch text and binding that must stay
/// byte-identical to <c>main</c> (SQL Server resource GET-many, selected pages, the guarded and
/// non-fast single-document batches, and the single-document fast path on both engines), computed at
/// <c>cc179e722</c>. They are guards, not revert-sensitive tests: they pass before and after a change that
/// keeps these texts and bindings intact, and fail on any drift.
/// </summary>
/// <remarks>
/// The fixture is the authoritative DS 5.2 <c>StudentSchoolAssociation</c>, chosen because its compiled
/// read plan has child tables, descriptor projections over more than one table, and a document-reference
/// lookup over more than one table; <see cref="It_uses_a_fixture_with_multi_table_projections" /> fails if
/// that stops being true.
/// </remarks>
[TestFixture]
public class Given_Hydration_Batches_Pinned_Against_Main
{
    private const string Ds52FixturePath =
        "../Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json";

    private const string GuardPredicateSql = "@CapturedTargetDocumentId IS NOT NULL";

    private static readonly QualifiedResourceName _resource = new("Ed-Fi", "StudentSchoolAssociation");

    private static readonly Guid _collisionValue = Guid.Parse("6f1c2a63-6d1e-4c43-9a52-3d1f2a7b9c10");

    /// <summary>
    /// Pin id to the SHA-256 (lowercase hex) of the pinned text, computed on <c>main</c> at
    /// <c>cc179e722</c>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> _pins = new Dictionary<string, string>(
        StringComparer.Ordinal
    )
    {
        ["mssql.candidate.traditional.collision.page_keyset.binding"] =
            "88de3309111fd1141e5a7049e54835d5f7c1030368751077471d707d1ee3e5e3",
        ["mssql.candidate.traditional.documentid.count.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.fastpath.binding"] = "d905d8da3d6cf4da90d9d8d4b752926a406f57c38d34d7b577b47446fee1786e",
        ["mssql.fastpath.descriptors-false.references-false.build"] =
            "a9f99f636210342f07f99849308e78e17adbc04506c02a881aa7a8881e3182d6",
        ["mssql.fastpath.descriptors-false.references-false.consistent"] =
            "ed767cdc799defb2cfab6ec312e4d2f8a01f883c5c2803bf8310c05d3fe9d137",
        ["mssql.fastpath.descriptors-false.references-false.guarded"] =
            "a9f99f636210342f07f99849308e78e17adbc04506c02a881aa7a8881e3182d6",
        ["mssql.fastpath.descriptors-false.references-true.build"] =
            "0195a1ae1ccc135ded7a6032b0e80c230073e6dbb77974bc89e3ddc92b1b422b",
        ["mssql.fastpath.descriptors-false.references-true.consistent"] =
            "0388314fc234cb1990a0aae44d0457ff7008a1a40561909f531970aa35370f3b",
        ["mssql.fastpath.descriptors-false.references-true.guarded"] =
            "0195a1ae1ccc135ded7a6032b0e80c230073e6dbb77974bc89e3ddc92b1b422b",
        ["mssql.fastpath.descriptors-true.references-false.build"] =
            "d2e002608e67e236f55569017b2e45acd261a64752a0f3214195c9ec2b746511",
        ["mssql.fastpath.descriptors-true.references-false.consistent"] =
            "316ef4cacb5981c8f5a1080358ac629bbf9b69ab20a7b2e75e19f5a89e0131c0",
        ["mssql.fastpath.descriptors-true.references-false.guarded"] =
            "d2e002608e67e236f55569017b2e45acd261a64752a0f3214195c9ec2b746511",
        ["mssql.fastpath.descriptors-true.references-true.build"] =
            "8605988aa7950171e24d3fbe1ee89e6f6b2f24c659bcf6ebbb29e1a492548aca",
        ["mssql.fastpath.descriptors-true.references-true.consistent"] =
            "d57a6e10c13180197f438b27e2d933d347f3beaa905232b96c89ff81df793b67",
        ["mssql.fastpath.descriptors-true.references-true.guarded"] =
            "8605988aa7950171e24d3fbe1ee89e6f6b2f24c659bcf6ebbb29e1a492548aca",
        ["mssql.query.cursor.contentversion.pagesize500.binding"] =
            "7c4bb5ee8d6b4a2402926c849aaef33c04b44a75d7e67c14029acb33821d2bd7",
        ["mssql.query.cursor.contentversion.pagesize500.build"] =
            "177f97b56110f4c8dcb3ae449773aaebb4beb3d6163d9f08c63f352f491bf2c2",
        ["mssql.query.cursor.contentversion.pagesize500.consistent"] =
            "baa2ded71b448e07a212e4efb1da9d5efa255eea448d166b1edfaba673dc778e",
        ["mssql.query.cursor.documentid.pagesize25.binding"] =
            "a5c3c41d7feaa3006457a9a5a787d5e8724259375677d5eade72c77dd0afa859",
        ["mssql.query.cursor.documentid.pagesize25.build"] =
            "3e61d8bcb41037906180b78108e6fff0b941b71e200c3eb47120a2d5576f662f",
        ["mssql.query.cursor.documentid.pagesize25.consistent"] =
            "8a7c10eddb59909201ba347082b876ffb49000520febf3f25ee235fd1a5d4429",
        ["mssql.query.cursor.documentid.zero.binding"] =
            "bdafea677e40c52ba87faf171a374de9e899a29656974d19c81d501afda3aa08",
        ["mssql.query.cursor.documentid.zero.build"] =
            "39e505628982e7170825f51f2e6329b9fb55c05bafa63c3a3d24e320692e2951",
        ["mssql.query.cursor.documentid.zero.consistent"] =
            "567bee54ab8b83ac8a20f078a4ae95b88311b886d027339f9a760d1b3bb078dd",
        ["mssql.query.traditional.collision.page_keyset.binding"] =
            "88de3309111fd1141e5a7049e54835d5f7c1030368751077471d707d1ee3e5e3",
        ["mssql.query.traditional.collision.Page_Keyset.binding"] =
            "ad5e1b63a9f196c2b81872697fdf8163461ca76c4238985a3af196b3fcb6d279",
        ["mssql.query.traditional.collision.Page_Keyset.build"] =
            "23babc49d363149ec841d44d1437fc07383a139066a191f86c1035db9d6844ba",
        ["mssql.query.traditional.collision.page_keyset.build"] =
            "7070c47caec19e3c8c1fa33574f6a4335ba979f92e7c335e9b120ea60e6ade91",
        ["mssql.query.traditional.collision.Page_Keyset.consistent"] =
            "65a1247638dadfea98792876ad6070417998131d345a2711e2d02a00795fb684",
        ["mssql.query.traditional.collision.page_keyset.consistent"] =
            "dbdfa5a6de3d9c5c08d8285ee61d94ce4a4cbbeab1cc64dbd71ac5596460811f",
        ["mssql.query.traditional.contentversion.count.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.query.traditional.contentversion.count.limit25.build"] =
            "0185cc6ca751ab622b868d700fc4ccc6d9f435c232dd6d84a63e09993e59540b",
        ["mssql.query.traditional.contentversion.count.limit25.consistent"] =
            "0656bc4d5acaa703f3097241db85cf7478645c042b76dd4df37515f05fc69422",
        ["mssql.query.traditional.contentversion.count.zero.binding"] =
            "d14daf1608168d788150c3a546f1b3b5b4c6255ef6a5aa8c7adf5bf95884121f",
        ["mssql.query.traditional.contentversion.count.zero.build"] =
            "3716f436e47eb999378053ad141b675156f883da50d6589bfbc74d1d3a3476f7",
        ["mssql.query.traditional.contentversion.count.zero.consistent"] =
            "2c47709c11ac6793ebb11f02277b103a0b4b57bbf5b34eb00e60de34cccbf1ff",
        ["mssql.query.traditional.documentid.count.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.query.traditional.documentid.count.limit25.build"] =
            "2ed3841369ea569dae4374eff92cb4040c5a57bd91d5dc61bf3ba25d689615b6",
        ["mssql.query.traditional.documentid.count.limit25.consistent"] =
            "73324ace32cdb4dfa14291f71d37e9c575a5ac13fee14f73cac4b66ea5c689be",
        ["mssql.query.traditional.documentid.count.limit500.binding"] =
            "514086b433d7f911f0229906e21265daec9bb2ce56742e4211b5aa26277d142d",
        ["mssql.query.traditional.documentid.count.limit500.build"] =
            "2ed3841369ea569dae4374eff92cb4040c5a57bd91d5dc61bf3ba25d689615b6",
        ["mssql.query.traditional.documentid.count.limit500.consistent"] =
            "73324ace32cdb4dfa14291f71d37e9c575a5ac13fee14f73cac4b66ea5c689be",
        ["mssql.query.traditional.documentid.count.zero.binding"] =
            "d14daf1608168d788150c3a546f1b3b5b4c6255ef6a5aa8c7adf5bf95884121f",
        ["mssql.query.traditional.documentid.count.zero.build"] =
            "b89a6e61db38caaa1f2c8f8b107e3b91454667ea70688383ecf2da670f9b1d9c",
        ["mssql.query.traditional.documentid.count.zero.consistent"] =
            "4953ba6e175e0c50f09b06ef240ccd49aee5726675ca61fa6814d37e5115fe44",
        ["mssql.query.traditional.documentid.nocount.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.query.traditional.documentid.nocount.limit25.build"] =
            "786d5cb4d6112fd7a084f3f738f5bd3d336a83b72ce6b911cb49edadc8d35a5f",
        ["mssql.query.traditional.documentid.nocount.limit25.consistent"] =
            "4bd85fd5fb07a81a87edbf9cc92882100d630c89724aec1dbc5f96edcbf33ba6",
        ["mssql.selected.0.binding"] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
        ["mssql.selected.0.build"] = "9da10c8409aaca1629e13d76e5ec766c4d1ebd240bd740396268f781465df391",
        ["mssql.selected.0.consistent"] = "1766c0fa4f7c181366e9ba0bc40aed10d8d3530d80584ebf648075b18c219d6c",
        ["mssql.selected.1.binding"] = "e8f5edf05c29bf003235b034b1d4f33ed60f35385c1e92d41a035932de1f0917",
        ["mssql.selected.1.build"] = "b1dc41c015e9bb9bb9b3cd6e39442120433014863e6c3db8c06b07bedead6746",
        ["mssql.selected.1.consistent"] = "32d1079acb086817b60b6d92ed71a6a142a12f5ce982114424ec0f7d3e6b83f8",
        ["mssql.selected.25.binding"] = "5b3ff978db5a8b713a559d81cfece91e977362340fdd46b4860e4d522ff794c9",
        ["mssql.selected.25.build"] = "b1dc41c015e9bb9bb9b3cd6e39442120433014863e6c3db8c06b07bedead6746",
        ["mssql.selected.25.consistent"] = "32d1079acb086817b60b6d92ed71a6a142a12f5ce982114424ec0f7d3e6b83f8",
        ["mssql.selected.500.binding"] = "8e6321fb1be97505491caac060c20db9afebef0467ca1db764d5b7b37da40f6d",
        ["mssql.selected.500.build"] = "b1dc41c015e9bb9bb9b3cd6e39442120433014863e6c3db8c06b07bedead6746",
        ["mssql.selected.500.consistent"] =
            "32d1079acb086817b60b6d92ed71a6a142a12f5ce982114424ec0f7d3e6b83f8",
        ["mssql.single.guarded.nonfast.build"] =
            "cc279baa2d20bf3e08030bfa6c0a3265a8e3c1c4ddfa92f6965d3b7ada609ca4",
        ["mssql.single.nonfast.binding"] = "d905d8da3d6cf4da90d9d8d4b752926a406f57c38d34d7b577b47446fee1786e",
        ["mssql.single.nonfast.build"] = "24f6cd8d04e5745bae603194570796c95e46913826b0333832822d940f664344",
        ["mssql.single.nonfast.consistent"] =
            "675874f197c266ad28939a05d7d0c88675391d8baa1525fffcb66bac742569f5",
        ["pgsql.fastpath.binding"] = "4e5d4aabb81f97bea5a71551e12a91022e095e73a1ed9556ca6776ceccfa6102",
        ["pgsql.fastpath.descriptors-false.references-false.build"] =
            "804db6b567e3755e74d4b5c47a5980eff3001174decacff803e5267418e273a3",
        ["pgsql.fastpath.descriptors-false.references-false.consistent"] =
            "3f00ec148e825cfcfdbba4e18a301042e111a5d81f5195c322ec09fac36a106d",
        ["pgsql.fastpath.descriptors-false.references-false.guarded"] =
            "804db6b567e3755e74d4b5c47a5980eff3001174decacff803e5267418e273a3",
        ["pgsql.fastpath.descriptors-false.references-true.build"] =
            "5aed20d8f5dd4f42e279b91150bca594014039eb42f05ce00899fd0e84d2e190",
        ["pgsql.fastpath.descriptors-false.references-true.consistent"] =
            "2643c694919c0ea424fea0869c8c99c48ffe57130ebfcda71f44b59733c01c4d",
        ["pgsql.fastpath.descriptors-false.references-true.guarded"] =
            "5aed20d8f5dd4f42e279b91150bca594014039eb42f05ce00899fd0e84d2e190",
        ["pgsql.fastpath.descriptors-true.references-false.build"] =
            "5cbf767506d7f099fa15401349fc2ce327f9e0f9d988a6bba4574d48660f42ad",
        ["pgsql.fastpath.descriptors-true.references-false.consistent"] =
            "9a83ae12d03158247146c9448ccffb6aa26f5f9fe32be804bea4fd6136bff40c",
        ["pgsql.fastpath.descriptors-true.references-false.guarded"] =
            "5cbf767506d7f099fa15401349fc2ce327f9e0f9d988a6bba4574d48660f42ad",
        ["pgsql.fastpath.descriptors-true.references-true.build"] =
            "9b1850630d0b3c9e9a87ca432b69e3e2bd38680455ba917fb4524b25dba3819e",
        ["pgsql.fastpath.descriptors-true.references-true.consistent"] =
            "2088357c83dcffcb59de0160c88288a40023d75ad2ff2cbfc715f5f54089cf5d",
        ["pgsql.fastpath.descriptors-true.references-true.guarded"] =
            "9b1850630d0b3c9e9a87ca432b69e3e2bd38680455ba917fb4524b25dba3819e",
    };

    private readonly Dictionary<string, Func<string>> _producers = new(StringComparer.Ordinal);

    private ResourceReadPlan _mssqlPlan = null!;
    private ResourceReadPlan _pgsqlPlan = null!;

    private static IEnumerable<string> PinIds() => _pins.Keys.Order(StringComparer.Ordinal);

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var compiler = new MappingSetCompiler();
        _mssqlPlan = compiler
            .Compile(RuntimePlanFixtureModelSetBuilder.Build(Ds52FixturePath, SqlDialect.Mssql))
            .ReadPlansByResource[_resource];
        _pgsqlPlan = compiler
            .Compile(RuntimePlanFixtureModelSetBuilder.Build(Ds52FixturePath, SqlDialect.Pgsql))
            .ReadPlansByResource[_resource];

        RegisterMssqlQueryKeysets();
        RegisterMssqlSelectedPages();
        RegisterMssqlSingleDocumentKeysets();
        RegisterFastPath(SqlDialect.Mssql, _mssqlPlan);
        RegisterFastPath(SqlDialect.Pgsql, _pgsqlPlan);
    }

    [Test]
    public void It_uses_a_fixture_with_multi_table_projections()
    {
        foreach (var plan in new[] { _mssqlPlan, _pgsqlPlan })
        {
            plan.TablePlansInDependencyOrder.Length.Should().BeGreaterThan(1);
            plan.DescriptorProjectionPlansInOrder.SelectMany(descriptorPlan =>
                    descriptorPlan.SourcesInOrder.Select(source => source.Table)
                )
                .Distinct()
                .Count()
                .Should()
                .BeGreaterThan(1);
            plan.DocumentReferenceLookup.Should().NotBeNull();
            plan.DocumentReferenceLookup!.SourcesInOrder.Select(source => source.Table)
                .Distinct()
                .Count()
                .Should()
                .BeGreaterThan(1);
        }
    }

    [Test]
    public void It_pins_every_produced_text_and_produces_every_pin()
    {
        _producers.Keys.Should().BeEquivalentTo(_pins.Keys);
    }

    [TestCaseSource(nameof(PinIds))]
    public void It_keeps_the_pinned_text(string pinId)
    {
        _producers.Should().ContainKey(pinId);

        var text = _producers[pinId]();
        var actual = Sha256(text);

        actual
            .Should()
            .Be(_pins[pinId], $"pin '{pinId}' must stay byte-identical to main; actual text:\n{text}");
    }

    /// <summary>
    /// The SQL Server candidate command the repository builds binds a non-colliding planned query exactly
    /// as <c>main</c> bound it: the JSON carrier is a declared batch variable, not a parameter.
    /// </summary>
    [Test]
    public void It_binds_the_sql_server_candidate_command_as_pinned_for_a_non_colliding_query()
    {
        var keyset = Traditional(
            _mssqlPlan,
            SqlDialect.Mssql,
            PageOrderingMode.DocumentId,
            includeTotalCount: true,
            limit: 25L
        );

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlPlan,
            keyset
        );

        Sha256(DescribeRelationalParameters(new SqlCommand(), command))
            .Should()
            .Be(_pins["mssql.candidate.traditional.documentid.count.limit25.binding"]);
    }

    /// <summary>
    /// Building the candidate command for a query whose field is planned as <c>@page_keyset</c> moves the
    /// field in that command only: the same planned query still hydrates and binds exactly as pinned.
    /// </summary>
    [Test]
    public void It_keeps_the_pinned_hydration_text_and_binding_after_the_candidate_command_moved_a_collider()
    {
        var keyset = CollidingTraditional(_mssqlPlan, SqlDialect.Mssql, "page_keyset");

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlPlan,
            keyset
        );

        command.Parameters.Select(static parameter => parameter.Name).Should().Contain("@page_keyset_2");
        Sha256(
                HydrationBatchBuilder.Build(
                    _mssqlPlan,
                    keyset,
                    SqlDialect.Mssql,
                    new HydrationExecutionOptions()
                )
            )
            .Should()
            .Be(_pins["mssql.query.traditional.collision.page_keyset.build"]);
        Sha256(
                HydrationBatchBuilder.BuildConsistent(
                    _mssqlPlan,
                    keyset,
                    SqlDialect.Mssql,
                    new HydrationExecutionOptions()
                )
            )
            .Should()
            .Be(_pins["mssql.query.traditional.collision.page_keyset.consistent"]);
        Sha256(DescribeBinding(new SqlCommand(), keyset))
            .Should()
            .Be(_pins["mssql.query.traditional.collision.page_keyset.binding"]);
        Sha256(DescribeCandidateBinding(new SqlCommand(), keyset))
            .Should()
            .Be(_pins["mssql.candidate.traditional.collision.page_keyset.binding"]);
    }

    private void RegisterMssqlQueryKeysets()
    {
        const SqlDialect Dialect = SqlDialect.Mssql;
        var plan = _mssqlPlan;
        var cases = new (string Id, PageKeysetSpec.Query Keyset)[]
        {
            (
                "traditional.documentid.count.limit25",
                Traditional(plan, Dialect, PageOrderingMode.DocumentId, includeTotalCount: true, limit: 25L)
            ),
            (
                "traditional.documentid.count.limit500",
                Traditional(plan, Dialect, PageOrderingMode.DocumentId, includeTotalCount: true, limit: 500L)
            ),
            (
                "traditional.documentid.nocount.limit25",
                Traditional(plan, Dialect, PageOrderingMode.DocumentId, includeTotalCount: false, limit: 25L)
            ),
            (
                "traditional.documentid.count.zero",
                Traditional(plan, Dialect, PageOrderingMode.DocumentId, includeTotalCount: true, limit: 0L)
            ),
            (
                "traditional.contentversion.count.limit25",
                Traditional(
                    plan,
                    Dialect,
                    PageOrderingMode.ContentVersion,
                    includeTotalCount: true,
                    limit: 25L
                )
            ),
            (
                "traditional.contentversion.count.zero",
                Traditional(
                    plan,
                    Dialect,
                    PageOrderingMode.ContentVersion,
                    includeTotalCount: true,
                    limit: 0L
                )
            ),
            (
                "cursor.documentid.pagesize25",
                Cursor(plan, Dialect, PageOrderingMode.DocumentId, pageSize: 25L)
            ),
            ("cursor.documentid.zero", Cursor(plan, Dialect, PageOrderingMode.DocumentId, pageSize: 0L)),
            (
                "cursor.contentversion.pagesize500",
                Cursor(plan, Dialect, PageOrderingMode.ContentVersion, pageSize: 500L)
            ),
            ("traditional.collision.page_keyset", CollidingTraditional(plan, Dialect, "page_keyset")),
            ("traditional.collision.Page_Keyset", CollidingTraditional(plan, Dialect, "Page_Keyset")),
        };

        foreach (var (id, keyset) in cases)
        {
            RegisterBatches($"mssql.query.{id}", plan, keyset, Dialect, new HydrationExecutionOptions());
            _producers[$"mssql.query.{id}.binding"] = () => DescribeBinding(new SqlCommand(), keyset);
        }

        var candidateKeyset = cases[0].Keyset;
        _producers["mssql.candidate.traditional.documentid.count.limit25.binding"] = () =>
            DescribeCandidateBinding(new SqlCommand(), candidateKeyset);
        _producers["mssql.candidate.traditional.collision.page_keyset.binding"] = () =>
            DescribeCandidateBinding(new SqlCommand(), cases[^2].Keyset);
    }

    private void RegisterMssqlSelectedPages()
    {
        const SqlDialect Dialect = SqlDialect.Mssql;

        foreach (var size in new[] { 0, 1, 25, 500 })
        {
            // Non-ascending, so a binding that re-orders the ids would change the pinned value.
            var keyset = new PageKeysetSpec.SelectedPage([
                .. Enumerable.Range(0, size).Select(index => 10_000L + ((index * 7919L) % 1_000L)),
            ]);
            RegisterBatches(
                $"mssql.selected.{size}",
                _mssqlPlan,
                keyset,
                Dialect,
                new HydrationExecutionOptions()
            );
            _producers[$"mssql.selected.{size}.binding"] = () => DescribeBinding(new SqlCommand(), keyset);
        }
    }

    private void RegisterMssqlSingleDocumentKeysets()
    {
        var options = new HydrationExecutionOptions(UseSingleDocumentFastPath: false);
        var keyset = new PageKeysetSpec.Single(42L);

        RegisterBatches("mssql.single.nonfast", _mssqlPlan, keyset, SqlDialect.Mssql, options);
        _producers["mssql.single.nonfast.binding"] = () => DescribeBinding(new SqlCommand(), keyset);
        _producers["mssql.single.guarded.nonfast.build"] = () =>
            HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
                _mssqlPlan,
                SqlDialect.Mssql,
                options,
                GuardPredicateSql
            );
    }

    private void RegisterFastPath(SqlDialect dialect, ResourceReadPlan plan)
    {
        var prefix = dialect == SqlDialect.Mssql ? "mssql" : "pgsql";
        var keyset = new PageKeysetSpec.Single(42L);

        foreach (var includeDescriptorProjection in new[] { false, true })
        {
            foreach (var includeDocumentReferenceLookup in new[] { false, true })
            {
                var options = new HydrationExecutionOptions(
                    IncludeDescriptorProjection: includeDescriptorProjection,
                    IncludeDocumentReferenceLookup: includeDocumentReferenceLookup,
                    UseSingleDocumentFastPath: true
                );
                var id =
                    $"{prefix}.fastpath.descriptors-{includeDescriptorProjection}.references-{includeDocumentReferenceLookup}".ToLowerInvariant();
                RegisterBatches(id, plan, keyset, dialect, options);
                _producers[$"{id}.guarded"] = () =>
                    HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
                        plan,
                        dialect,
                        options,
                        GuardPredicateSql
                    );
            }
        }

        _producers[$"{prefix}.fastpath.binding"] = () =>
            DescribeBinding(dialect == SqlDialect.Mssql ? new SqlCommand() : new NpgsqlCommand(), keyset);
    }

    private void RegisterBatches(
        string id,
        ResourceReadPlan plan,
        PageKeysetSpec keyset,
        SqlDialect dialect,
        HydrationExecutionOptions options
    )
    {
        _producers[$"{id}.build"] = () => HydrationBatchBuilder.Build(plan, keyset, dialect, options);
        _producers[$"{id}.consistent"] = () =>
            HydrationBatchBuilder.BuildConsistent(plan, keyset, dialect, options);
    }

    private static PageKeysetSpec.Query Traditional(
        ResourceReadPlan plan,
        SqlDialect dialect,
        PageOrderingMode orderingMode,
        bool includeTotalCount,
        long limit
    ) =>
        CompileQuery(
            plan,
            dialect,
            new PageCandidateMode.Traditional(
                IncludeTotalCountSql: includeTotalCount,
                OrderingMode: orderingMode
            ),
            orderingMode,
            [],
            new Dictionary<string, object?>
            {
                [PageCandidateParameterNames.Offset] = 50L,
                [PageCandidateParameterNames.Limit] = limit,
            }
        );

    private static PageKeysetSpec.Query Cursor(
        ResourceReadPlan plan,
        SqlDialect dialect,
        PageOrderingMode orderingMode,
        long pageSize
    ) =>
        CompileQuery(
            plan,
            dialect,
            new PageCandidateMode.Cursor(OrderingMode: orderingMode),
            orderingMode,
            [],
            new Dictionary<string, object?>
            {
                [PageCandidateParameterNames.CursorInclusiveMinimum] = 100L,
                [PageCandidateParameterNames.CursorInclusiveMaximum] = 900L,
                [PageCandidateParameterNames.PageSize] = pageSize,
            }
        );

    /// <summary>
    /// A traditional page whose filter parameter carries the name a query field sanitizing to
    /// <paramref name="parameterName" /> is allocated on <c>main</c>.
    /// </summary>
    private static PageKeysetSpec.Query CollidingTraditional(
        ResourceReadPlan plan,
        SqlDialect dialect,
        string parameterName
    ) =>
        CompileQuery(
            plan,
            dialect,
            new PageCandidateMode.Traditional(IncludeTotalCountSql: true),
            PageOrderingMode.DocumentId,
            [
                new QueryValuePredicate(
                    new QueryPredicateTarget.DocumentUuid(),
                    QueryComparisonOperator.Equal,
                    parameterName
                ),
            ],
            new Dictionary<string, object?>
            {
                [PageCandidateParameterNames.Offset] = 0L,
                [PageCandidateParameterNames.Limit] = 25L,
                [parameterName] = _collisionValue,
            }
        );

    private static PageKeysetSpec.Query CompileQuery(
        ResourceReadPlan plan,
        SqlDialect dialect,
        PageCandidateMode mode,
        PageOrderingMode orderingMode,
        IReadOnlyList<QueryValuePredicate> predicates,
        IReadOnlyDictionary<string, object?> parameterValues
    )
    {
        var compiled = new PageDocumentIdSqlCompiler(dialect).Compile(
            new PageDocumentIdQuerySpec(
                RootTable: plan.Model.Root.Table,
                Predicates: predicates,
                UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                Mode: mode
            )
        );

        return new PageKeysetSpec.Query(compiled, parameterValues, orderingMode);
    }

    private static string DescribeBinding(DbCommand command, PageKeysetSpec keyset)
    {
        using (command)
        {
            HydrationBatchBuilder.AddParameters(command, keyset);
            return DescribeParameters(command);
        }
    }

    /// <summary>
    /// The read-acceleration candidate command's parameters, bound the way the repository binds them
    /// (<c>RelationalDocumentStoreRepository.BuildQueryCandidateSelectionParameters</c> and the
    /// provider executors: name, value, then the binding's own configuration).
    /// </summary>
    private static string DescribeCandidateBinding(DbCommand command, PageKeysetSpec.Query keyset)
    {
        using (command)
        {
            foreach (
                var binding in PlannedQueryParameterBinder.BindParameters(
                    keyset.Plan,
                    keyset.ParameterValues,
                    "Pinned candidate selection keyset",
                    "Pinned candidate selection parameter",
                    "Unsupported pinned candidate selection parameter binding kind."
                )
            )
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = binding.Name;
                parameter.Value = binding.Value ?? DBNull.Value;
                binding.ConfigureParameter?.Invoke(parameter);
                command.Parameters.Add(parameter);
            }

            return DescribeParameters(command);
        }
    }

    /// <summary>
    /// A repository-built command's parameters, applied the way the provider executors apply them: name,
    /// value, then the binding's own configuration.
    /// </summary>
    private static string DescribeRelationalParameters(DbCommand command, RelationalCommand relationalCommand)
    {
        using (command)
        {
            foreach (var relationalParameter in relationalCommand.Parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = relationalParameter.Name;
                parameter.Value = relationalParameter.Value ?? DBNull.Value;
                relationalParameter.ConfigureParameter?.Invoke(parameter);
                command.Parameters.Add(parameter);
            }

            return DescribeParameters(command);
        }
    }

    private static string DescribeParameters(DbCommand command)
    {
        StringBuilder description = new();

        foreach (DbParameter parameter in command.Parameters)
        {
            var providerType = parameter switch
            {
                SqlParameter sqlParameter => sqlParameter.SqlDbType.ToString(),
                NpgsqlParameter npgsqlParameter => npgsqlParameter.NpgsqlDbType.ToString(),
                _ => "unknown",
            };

            description
                .Append(parameter.ParameterName)
                .Append('|')
                .Append(parameter.DbType)
                .Append('|')
                .Append(providerType)
                .Append('|')
                .Append(parameter.Size.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(DescribeValue(parameter.Value))
                .Append('\n');
        }

        return description.ToString();
    }

    private static string DescribeValue(object? value) =>
        value switch
        {
            null or DBNull => "NULL",
            IFormattable formattable =>
                $"{value.GetType().Name}:{formattable.ToString(null, CultureInfo.InvariantCulture)}",
            _ => $"{value.GetType().Name}:{value}",
        };

    private static string Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
