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
/// Characterization guards: the SHA-256 of every hydration batch text and binding that must not change by
/// accident (SQL Server resource GET-many, selected pages, the guarded and non-fast single-document
/// batches, and the single-document fast path on both engines). They are guards, not revert-sensitive
/// tests: they pass before and after a change that keeps these texts and bindings intact, and fail on any
/// drift. The SQL Server page batches were pinned again when their joins started from the page (see
/// <see cref="MssqlPagePlanning" />); the fast path and every binding are still as computed at
/// <c>cc179e722</c>.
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
    /// Pin id to the SHA-256 (lowercase hex) of the pinned text.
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
            "a873a5270b8c3183deb5ec746daca15117823d3d869a3d2665cca79ae05aaea6",
        ["mssql.query.cursor.contentversion.pagesize500.consistent"] =
            "a7b4d4c47c5c53af795c5b659fbafebcf9b94ef0599c43b584cc88d88338a64c",
        ["mssql.query.cursor.documentid.pagesize25.binding"] =
            "a5c3c41d7feaa3006457a9a5a787d5e8724259375677d5eade72c77dd0afa859",
        ["mssql.query.cursor.documentid.pagesize25.build"] =
            "f3e28de4abeccd76383e9592309f55c6ae91b55063e54acd99a3c784333725d7",
        ["mssql.query.cursor.documentid.pagesize25.consistent"] =
            "aa788e947cddc98cbab5c4ac9117c809d4bb2380ef9ac843ab826530210f83c5",
        ["mssql.query.cursor.documentid.zero.binding"] =
            "bdafea677e40c52ba87faf171a374de9e899a29656974d19c81d501afda3aa08",
        ["mssql.query.cursor.documentid.zero.build"] =
            "2e727539f93848f732a4e4aaacb3150792386aa22bfbd61de0c979c2baeb448b",
        ["mssql.query.cursor.documentid.zero.consistent"] =
            "7ca628b92abea4104aea4679f06a855b408bce11584e2015b0ed51c11c174fd8",
        ["mssql.query.traditional.collision.page_keyset.binding"] =
            "88de3309111fd1141e5a7049e54835d5f7c1030368751077471d707d1ee3e5e3",
        ["mssql.query.traditional.collision.Page_Keyset.binding"] =
            "ad5e1b63a9f196c2b81872697fdf8163461ca76c4238985a3af196b3fcb6d279",
        ["mssql.query.traditional.collision.Page_Keyset.build"] =
            "48aaf2b7145e35e8fc3a7e891f03c26f1d19e600be75962e341db3955b78248d",
        ["mssql.query.traditional.collision.page_keyset.build"] =
            "eca842bd9b00701073a4ca866a9eb90fc0488b3cad074c81a0b785b66de115ae",
        ["mssql.query.traditional.collision.Page_Keyset.consistent"] =
            "a7a7ba96f766b63fc6d0eb84226dc60adeadc4e1065e459f31b75630513e7da9",
        ["mssql.query.traditional.collision.page_keyset.consistent"] =
            "8a5e3a5006a1d5702867f03d220815dc575fb394a641fca691ef724d0d245991",
        ["mssql.query.traditional.contentversion.count.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.query.traditional.contentversion.count.limit25.build"] =
            "e1f1748d2a8341cb2ce90b49c2d7b4869053091d9fc2ed407ee500e039d89aba",
        ["mssql.query.traditional.contentversion.count.limit25.consistent"] =
            "aa0fe03613eb0040e422f6dc2fffef0e4c9f82c7e27ae17cbf412aa2219f5cee",
        ["mssql.query.traditional.contentversion.count.zero.binding"] =
            "d14daf1608168d788150c3a546f1b3b5b4c6255ef6a5aa8c7adf5bf95884121f",
        ["mssql.query.traditional.contentversion.count.zero.build"] =
            "a65d6fc210ec0befbfa63d1e39c75f48966455af4d688518dc44063e1d5c3e37",
        ["mssql.query.traditional.contentversion.count.zero.consistent"] =
            "8b646e0cfbe38db8488a23fd16ea8950c3a4b42599f408a542c8e12d121693ed",
        ["mssql.query.traditional.documentid.count.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.query.traditional.documentid.count.limit25.build"] =
            "450be70ba0f3d4e56d35918ba430aedef2b1c62d6d6b6620d56456fc37d460ff",
        ["mssql.query.traditional.documentid.count.limit25.consistent"] =
            "f3809261540a827a3d127caad0bd54a1dbae305db9098a749ab147ded9059c7b",
        ["mssql.query.traditional.documentid.count.limit500.binding"] =
            "514086b433d7f911f0229906e21265daec9bb2ce56742e4211b5aa26277d142d",
        ["mssql.query.traditional.documentid.count.limit500.build"] =
            "450be70ba0f3d4e56d35918ba430aedef2b1c62d6d6b6620d56456fc37d460ff",
        ["mssql.query.traditional.documentid.count.limit500.consistent"] =
            "f3809261540a827a3d127caad0bd54a1dbae305db9098a749ab147ded9059c7b",
        ["mssql.query.traditional.documentid.count.zero.binding"] =
            "d14daf1608168d788150c3a546f1b3b5b4c6255ef6a5aa8c7adf5bf95884121f",
        ["mssql.query.traditional.documentid.count.zero.build"] =
            "7670556261fb721d2a8a89bf99a63c2998a8ca9c75c3056a5cb4324c872143ca",
        ["mssql.query.traditional.documentid.count.zero.consistent"] =
            "2637d580b3854f875c1e53d7452de9597cc1c7f51a946d35e5263e00e5a7a36e",
        ["mssql.query.traditional.documentid.nocount.limit25.binding"] =
            "757a84600a9288195fa21abc3f30708c56156350f62ad7fe9e45c97aad38e717",
        ["mssql.query.traditional.documentid.nocount.limit25.build"] =
            "daf8cb5ede80102abe2469135ee436eeeeca0316b176b8f3da35f6d099077e08",
        ["mssql.query.traditional.documentid.nocount.limit25.consistent"] =
            "0ace71a10f863093421370db89a60a0a34d6d0bb46efb7a19a54affa159f6017",
        ["mssql.selected.0.binding"] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
        ["mssql.selected.0.build"] = "5472325dbd732e432235dd7097125e849983d036e3f75ec4286da5ed599f3dce",
        ["mssql.selected.0.consistent"] = "bbe1b5675d6ff49de6ff72e0416600ec052144369fd129ecd8502c98a1d5298b",
        ["mssql.selected.1.binding"] = "e8f5edf05c29bf003235b034b1d4f33ed60f35385c1e92d41a035932de1f0917",
        ["mssql.selected.1.build"] = "206076ae83c2a0af8796212028c8c5714df1ed246ebf606a0507733607001a49",
        ["mssql.selected.1.consistent"] = "dfdab9c4670583ff32cac0563c707b1723fc360a24b404510f425030bddfb341",
        ["mssql.selected.25.binding"] = "5b3ff978db5a8b713a559d81cfece91e977362340fdd46b4860e4d522ff794c9",
        ["mssql.selected.25.build"] = "206076ae83c2a0af8796212028c8c5714df1ed246ebf606a0507733607001a49",
        ["mssql.selected.25.consistent"] = "dfdab9c4670583ff32cac0563c707b1723fc360a24b404510f425030bddfb341",
        ["mssql.selected.500.binding"] = "8e6321fb1be97505491caac060c20db9afebef0467ca1db764d5b7b37da40f6d",
        ["mssql.selected.500.build"] = "206076ae83c2a0af8796212028c8c5714df1ed246ebf606a0507733607001a49",
        ["mssql.selected.500.consistent"] =
            "dfdab9c4670583ff32cac0563c707b1723fc360a24b404510f425030bddfb341",
        ["mssql.single.guarded.nonfast.build"] =
            "5db9e6ae0ecf6f999f9990c131fa1ae7e8f186a0cf10391b8f473534a5108493",
        ["mssql.single.nonfast.binding"] = "d905d8da3d6cf4da90d9d8d4b752926a406f57c38d34d7b577b47446fee1786e",
        ["mssql.single.nonfast.build"] = "15e07972032702bb4226b6775ab1c169565e776eb72b0d251e04dd6aa62a7efa",
        ["mssql.single.nonfast.consistent"] =
            "29d135470b86f26cefdca053151c825d2bd9d25cc66bce9c4269ecd15efc7ece",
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

        actual.Should().Be(_pins[pinId], $"pin '{pinId}' must stay as pinned; actual text:\n{text}");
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
