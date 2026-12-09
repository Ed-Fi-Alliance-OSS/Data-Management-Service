// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json.Nodes;
using Dapper;
using EdFi.DmsConfigurationService.Backend.AuthorizationMetadata;
using EdFi.DmsConfigurationService.Backend.Claims;
using EdFi.DmsConfigurationService.Backend.Claims.Models;
using EdFi.DmsConfigurationService.Backend.ClaimsDataLoader;
using EdFi.DmsConfigurationService.Backend.Deploy;
using EdFi.DmsConfigurationService.Backend.Models.ClaimsHierarchy;
using EdFi.DmsConfigurationService.Backend.Mssql.ClaimsDataLoader;
using EdFi.DmsConfigurationService.Backend.Mssql.Repositories;
using EdFi.DmsConfigurationService.Backend.Mssql.Tests.Integration.Jobs;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Backend.Services;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EdFi.DmsConfigurationService.Backend.Mssql.Tests.Integration;

/// <summary>
/// An isolated catalog for the DMS-1677 Reader survey upgrade. An old catalog is reproduced by
/// loading the embedded claims through script 42 and removing only the Reader assignment from the
/// DS 6.1 survey domain, which is what a pre-fix load left behind.
/// </summary>
internal sealed class SurveyCatalog
{
    public const string SurveyDomain = "http://ed-fi.org/identity/claims/domains/surveyDomain";
    public const string RelationshipBasedData =
        "http://ed-fi.org/identity/claims/domains/relationshipBasedData";
    public const string Reader = "EdFiAPIPublisherReader";
    public const int Script = 43;
    public const string ScriptName =
        "EdFi.DmsConfigurationService.Backend.Mssql.Deploy.Scripts.0043_Add_APIPublisherReader_Survey_Reads.sql";
    public const string ScriptIdentity = "0043_Add_APIPublisherReader_Survey_Reads";

    public static readonly string[] NamedClaimSets =
    [
        "EdFiSandbox",
        "EdFiAPIPublisherWriter",
        "EducationPreparationProgram",
        "SeedLoader",
    ];

    private static readonly string[] EdFiLeaves =
    [
        "survey",
        "surveyQuestion",
        "surveyQuestionResponse",
        "surveyResponse",
        "surveySection",
        "surveySectionResponse",
    ];

    public static string[] Leaves(string standard) =>
        standard == "6.1"
            ?
            [
                .. EdFiLeaves.Select(l => $"http://ed-fi.org/identity/claims/ed-fi/{l}"),
                "http://ed-fi.org/identity/claims/ed-fi/surveyResponsePersonTargetAssociation",
                "http://ed-fi.org/identity/claims/ed-fi/surveySectionResponsePersonTargetAssociation",
                "http://ed-fi.org/identity/claims/ed-fi/surveySectionAggregateResponse",
            ]
            :
            [
                .. EdFiLeaves.Select(l => $"http://ed-fi.org/identity/claims/ed-fi/{l}"),
                "http://ed-fi.org/identity/claims/tpdm/surveyResponsePersonTargetAssociation",
                "http://ed-fi.org/identity/claims/tpdm/surveySectionResponsePersonTargetAssociation",
            ];

    public JobUpgradeTestDatabase Database { get; } = new();

    public sealed record State(
        string[] Hierarchy,
        string[] ClaimSets,
        string[] ResourceClaims,
        string[] Journal
    );

    public IOptions<DatabaseOptions> DatabaseOptions =>
        Options.Create(
            new DatabaseOptions
            {
                DatabaseConnection = Database.ConnectionString,
                EncryptionKey = MssqlTestConfiguration.DatabaseOptions.Value.EncryptionKey,
            }
        );

    public ClaimsHierarchyRepository HierarchyRepository() =>
        new(DatabaseOptions, NullLogger<ClaimsHierarchyRepository>.Instance, new TestAuditContext());

    public IClaimSetRepository ClaimSetRepository() =>
        new ClaimSetRepository(
            DatabaseOptions,
            NullLogger<ClaimSetRepository>.Instance,
            HierarchyRepository(),
            new ClaimsHierarchyManager(),
            new TestAuditContext(),
            new TenantContextProvider()
        );

    public ClaimsProvider Provider(string standard, string? claimsDirectory = null) =>
        new(
            NullLogger<ClaimsProvider>.Instance,
            Options.Create(
                new ClaimsOptions
                {
                    ClaimsSource = claimsDirectory is null ? ClaimsSource.Embedded : ClaimsSource.Filesystem,
                    ClaimsDirectory = claimsDirectory ?? "",
                    DataStandardVersion = standard,
                }
            ),
            new ClaimsValidator(NullLogger<ClaimsValidator>.Instance),
            new ClaimsFragmentComposer(NullLogger<ClaimsFragmentComposer>.Instance)
        );

    public Backend.ClaimsDataLoader.ClaimsDataLoader Loader(
        string standard,
        string? claimsDirectory = null
    ) =>
        new(
            Provider(standard, claimsDirectory),
            ClaimSetRepository(),
            HierarchyRepository(),
            new ClaimsTableValidator(DatabaseOptions, NullLogger<ClaimsTableValidator>.Instance),
            new ClaimsDocumentRepository(DatabaseOptions, NullLogger<ClaimsDocumentRepository>.Instance),
            NullLogger<Backend.ClaimsDataLoader.ClaimsDataLoader>.Instance,
            new ResourceClaimMetadataRepository(
                DatabaseOptions,
                NullLogger<ResourceClaimMetadataRepository>.Instance
            )
        );

    /// <summary>Deploys through 42, loads the embedded claims and optionally leaves an old DS 6.1 catalog.</summary>
    public async Task PrepareAsync(string standard, bool oldCatalog)
    {
        Database.DeployThrough(Script - 1);
        (await Loader(standard).LoadInitialClaimsAsync()).Should().BeOfType<ClaimsDataLoadResult.Success>();

        if (oldCatalog)
        {
            await MutateAsync(roots => RemoveReader(Domain(roots)));
        }
    }

    public DatabaseDeployResult Deploy() => Database.Deploy(Script);

    public void DeployOk()
    {
        DatabaseDeployResult result = Deploy();
        if (result is DatabaseDeployResult.DatabaseDeployFailure failure)
        {
            Assert.Fail($"Deploy failed: {failure.Error}");
        }
    }

    public async Task<SqlConnection> OpenAsync()
    {
        SqlConnection connection = new(Database.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task<string> HierarchyJsonAsync()
    {
        await using SqlConnection connection = await OpenAsync();
        return await connection.QuerySingleAsync<string>("""SELECT Hierarchy FROM dmscs.ClaimsHierarchy;""");
    }

    public async Task<JsonArray> RootsAsync() => JsonNode.Parse(await HierarchyJsonAsync())!.AsArray();

    public async Task WriteHierarchyAsync(JsonNode hierarchy)
    {
        await using SqlConnection connection = await OpenAsync();
        await connection.ExecuteAsync(
            """UPDATE dmscs.ClaimsHierarchy SET Hierarchy = @Hierarchy;""",
            new { Hierarchy = hierarchy.ToJsonString() }
        );
    }

    public async Task MutateAsync(Action<JsonArray> mutation)
    {
        JsonArray roots = await RootsAsync();
        mutation(roots);
        await WriteHierarchyAsync(roots);
    }

    public async Task ExecuteAsync(string sql, object? parameters = null)
    {
        await using SqlConnection connection = await OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    public async Task<State> SnapshotAsync()
    {
        await using SqlConnection connection = await OpenAsync();
        return new State(
            [
                .. await connection.QueryAsync<string>(
                    """SELECT (SELECT h.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) FROM dmscs.ClaimsHierarchy h ORDER BY h.Id;"""
                ),
            ],
            [
                .. await connection.QueryAsync<string>(
                    """SELECT (SELECT c.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) FROM dmscs.ClaimSet c ORDER BY c.Id;"""
                ),
            ],
            [
                .. await connection.QueryAsync<string>(
                    """SELECT (SELECT r.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) FROM dmscs.ResourceClaim r ORDER BY r.Id;"""
                ),
            ],
            await Database.JournalAsync()
        );
    }

    public async Task<(
        DateTime Token,
        DateTime? ModifiedAt,
        string? ModifiedBy,
        DateTime CreatedAt,
        string? CreatedBy
    )> AuditAsync()
    {
        await using SqlConnection connection = await OpenAsync();
        var row = await connection.QuerySingleAsync<(DateTime, DateTime?, string?, DateTime, string?)>(
            """
            SELECT LastModifiedDate, LastModifiedAt, ModifiedBy, CreatedAt, CreatedBy
            FROM dmscs.ClaimsHierarchy;
            """
        );
        return row;
    }

    public async Task<SortedDictionary<string, string>> EffectiveAsync(string claimSetName)
    {
        var result = await HierarchyRepository().GetClaimsHierarchy();
        List<Claim> hierarchy = result.Should().BeOfType<ClaimsHierarchyGetResult.Success>().Subject.Claims;
        AuthorizationMetadataResponse response = await new AuthorizationMetadataResponseFactory(
            ClaimSetRepository()
        ).Create(claimSetName, hierarchy);
        ClaimSetMetadata metadata = response.ClaimSets.Single();

        SortedDictionary<string, string> policy = [];
        foreach (var claim in metadata.Claims)
        {
            var authorization = metadata.Authorizations.Single(a => a.Id == claim.AuthorizationId);
            policy[claim.Name] = string.Join(
                ";",
                authorization
                    .Actions.OrderBy(a => a.Name, StringComparer.Ordinal)
                    .Select(a =>
                        $"{a.Name}={string.Join("+", a.AuthorizationStrategies.Select(s => s.Name))}"
                    )
            );
        }

        return policy;
    }

    /// <summary>The effective policy of every named claim set on the survey leaves, keyed by set and leaf.</summary>
    public async Task<SortedDictionary<string, string>> NamedPolicyAsync(string standard)
    {
        SortedDictionary<string, string> combined = [];
        foreach (string claimSet in NamedClaimSets)
        {
            SortedDictionary<string, string> effective = await EffectiveAsync(claimSet);
            foreach (string leaf in Leaves(standard))
            {
                combined[$"{claimSet}|{leaf}"] = effective.GetValueOrDefault(leaf, "<none>");
            }
        }

        return combined;
    }

    public static async Task<string> ScriptTextAsync()
    {
        await using Stream stream = typeof(ClaimSetRepository).Assembly.GetManifestResourceStream(ScriptName)
            ?? throw new InvalidOperationException($"Embedded script {ScriptName} not found.");
        using StreamReader reader = new(stream);
        return await reader.ReadToEndAsync();
    }

    public async Task RunScriptDirectlyAsync() => await ExecuteAsync(await ScriptTextAsync());

    public static string ErrorText(DatabaseDeployResult result) =>
        result.Should().BeOfType<DatabaseDeployResult.DatabaseDeployFailure>().Subject.Error?.ToString()
        ?? "";

    public static IEnumerable<JsonNode> AllClaims(JsonArray claims)
    {
        foreach (JsonNode? claim in claims)
        {
            if (claim is null)
            {
                continue;
            }

            yield return claim;

            if (claim["claims"] is JsonArray children)
            {
                foreach (JsonNode child in AllClaims(children))
                {
                    yield return child;
                }
            }
        }
    }

    public static string? NameOf(JsonNode? node) => node?["name"]?.GetValue<string>();

    public static JsonObject Domain(JsonArray roots) =>
        AllClaims(roots).Single(c => NameOf(c) == SurveyDomain).AsObject();

    public static JsonObject Claim(JsonArray roots, string name) =>
        AllClaims(roots).Single(c => NameOf(c) == name).AsObject();

    public static JsonArray ClaimSetsOf(JsonObject claim)
    {
        if (claim["claimSets"] is not JsonArray claimSets)
        {
            claimSets = [];
            claim["claimSets"] = claimSets;
        }

        return claimSets;
    }

    public static JsonNode? ReaderOf(JsonObject claim) =>
        ClaimSetsOf(claim).SingleOrDefault(c => NameOf(c) == Reader);

    public static void RemoveReader(JsonObject domain) => ClaimSetsOf(domain).Remove(ReaderOf(domain));

    public static JsonObject Assignment(string name, params string[] actions) =>
        new()
        {
            ["name"] = name,
            ["actions"] = new JsonArray([.. actions.Select(a => (JsonNode)new JsonObject { ["name"] = a })]),
        };

    public static JsonObject DefaultFor(string action, string strategy) =>
        new()
        {
            ["actions"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = action,
                    ["authorizationStrategies"] = new JsonArray(new JsonObject { ["name"] = strategy }),
                }
            ),
        };

    /// <summary>Hierarchy JSON with the Reader assignment of the DS 6.1 survey domain removed.</summary>
    public static JsonArray WithoutReader(JsonArray roots)
    {
        JsonArray copy = JsonNode.Parse(roots.ToJsonString())!.AsArray();
        RemoveReader(Domain(copy));
        return copy;
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_an_old_ds61_catalog
{
    private SurveyCatalog _catalog = null!;
    private SurveyCatalog.State _before = null!;
    private SurveyCatalog.State _after = null!;
    private JsonArray _rootsBefore = null!;
    private JsonArray _rootsAfter = null!;
    private (
        DateTime Token,
        DateTime? ModifiedAt,
        string? ModifiedBy,
        DateTime CreatedAt,
        string? CreatedBy
    ) _auditBefore;
    private (
        DateTime Token,
        DateTime? ModifiedAt,
        string? ModifiedBy,
        DateTime CreatedAt,
        string? CreatedBy
    ) _auditAfter;
    private SortedDictionary<string, string> _namedBefore = null!;
    private SortedDictionary<string, string> _namedAfter = null!;
    private SortedDictionary<string, string> _readerBefore = null!;
    private SortedDictionary<string, string> _readerAfter = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _catalog = new SurveyCatalog();
        await _catalog.PrepareAsync("6.1", oldCatalog: true);
        _before = await _catalog.SnapshotAsync();
        _rootsBefore = await _catalog.RootsAsync();
        _auditBefore = await _catalog.AuditAsync();
        _namedBefore = await _catalog.NamedPolicyAsync("6.1");
        _readerBefore = await _catalog.EffectiveAsync(SurveyCatalog.Reader);

        _catalog.DeployOk();

        _after = await _catalog.SnapshotAsync();
        _rootsAfter = await _catalog.RootsAsync();
        _auditAfter = await _catalog.AuditAsync();
        _namedAfter = await _catalog.NamedPolicyAsync("6.1");
        _readerAfter = await _catalog.EffectiveAsync(SurveyCatalog.Reader);
    }

    [OneTimeTearDown]
    public async Task Drop() => await _catalog.Database.DropAsync();

    [Test]
    public void It_starts_from_a_catalog_whose_Reader_cannot_read_surveys()
    {
        foreach (string leaf in SurveyCatalog.Leaves("6.1"))
        {
            _readerBefore.Should().NotContainKey(leaf);
        }
    }

    [Test]
    public void It_adds_only_Read_and_ReadChanges_with_namespace_defaults()
    {
        JsonObject domain = SurveyCatalog.Domain(_rootsAfter);
        JsonNode reader = SurveyCatalog.ReaderOf(domain)!;
        reader.Should().NotBeNull();
        reader["actions"]!
            .AsArray()
            .Select(a => a!["name"]!.GetValue<string>())
            .Should()
            .Equal("Read", "ReadChanges");
        reader["actions"]!.AsArray().OfType<JsonObject>().Should().OnlyContain(a => a.Count == 1);

        foreach (string leaf in SurveyCatalog.Leaves("6.1"))
        {
            _readerAfter[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
        }

        // Equal to the pre-upgrade document once the one new grant is removed.
        JsonArray withoutNewGrant = SurveyCatalog.WithoutReader(_rootsAfter);
        JsonNode.DeepEquals(withoutNewGrant, _rootsBefore).Should().BeTrue();
    }

    [Test]
    public void It_leaves_the_catalog_and_resource_rows_unchanged()
    {
        _after.ClaimSets.Should().Equal(_before.ClaimSets);
        _after.ResourceClaims.Should().Equal(_before.ResourceClaims);
    }

    [Test]
    public void It_leaves_the_named_claim_set_policies_unchanged()
    {
        _namedAfter.Should().Equal(_namedBefore);
    }

    [Test]
    public void It_advances_the_token_and_records_the_migration_audit()
    {
        _auditAfter.Token.Should().BeAfter(_auditBefore.Token);
        _auditAfter.ModifiedBy.Should().Be(SurveyCatalog.ScriptIdentity);
        _auditAfter.ModifiedAt.Should().NotBeNull();
        _auditAfter.CreatedAt.Should().Be(_auditBefore.CreatedAt);
        _auditAfter.CreatedBy.Should().Be(_auditBefore.CreatedBy);
    }

    [Test]
    public void It_journals_the_script_once()
    {
        _after.Journal.Count(s => s == SurveyCatalog.ScriptName).Should().Be(1);
        _before.Journal.Should().NotContain(SurveyCatalog.ScriptName);
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_partial_root_assignment
{
    public static IEnumerable<TestCaseData> Cases()
    {
        yield return new TestCaseData(new[] { "Read" }, SurveyCatalog.Reader).SetName("only_Read");
        yield return new TestCaseData(new[] { "ReadChanges" }, SurveyCatalog.Reader).SetName(
            "only_ReadChanges"
        );
        yield return new TestCaseData(Array.Empty<string>(), SurveyCatalog.Reader).SetName("empty_actions");
        yield return new TestCaseData(new[] { "Read" }, "edfiapipublisherreader").SetName(
            "case_variant_spelling"
        );
    }

    [TestCaseSource(nameof(Cases))]
    public async Task It_completes_a_compatible_partial_assignment_once(string[] existing, string EdFiName)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
                SurveyCatalog
                    .ClaimSetsOf(SurveyCatalog.Domain(roots))
                    .Add(SurveyCatalog.Assignment(EdFiName, existing))
            );
            JsonArray before = await catalog.RootsAsync();
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            JsonNode reader = SurveyCatalog
                .ClaimSetsOf(SurveyCatalog.Domain(after))
                .Single(c =>
                    string.Equals(
                        SurveyCatalog.NameOf(c),
                        SurveyCatalog.Reader,
                        StringComparison.OrdinalIgnoreCase
                    )
                )!;
            reader["name"]!.GetValue<string>().Should().Be(EdFiName, "the existing spelling is kept");

            string[] names = [.. reader["actions"]!.AsArray().Select(a => a!["name"]!.GetValue<string>())];
            names.Should().BeEquivalentTo(["Read", "ReadChanges"], o => o.WithoutStrictOrdering());
            names
                .Take(existing.Length)
                .Should()
                .Equal(existing, "existing action objects and order are retained");
            names.Should().OnlyHaveUniqueItems();

            var auditAfter = await catalog.AuditAsync();
            auditAfter.Token.Should().BeAfter(auditBefore.Token);
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))
                .Where(kv => SurveyCatalog.Leaves("6.1").Contains(kv.Key))
                .Should()
                .OnlyContain(kv => kv.Value == "Read=NamespaceBased;ReadChanges=NamespaceBased")
                .And.HaveCount(9);
            JsonNode expectedReader = SurveyCatalog.ReaderOf(SurveyCatalog.Domain(before))!;
            foreach (string action in new[] { "Read", "ReadChanges" }.Except(existing))
            {
                expectedReader["actions"]!.AsArray().Add(new JsonObject { ["name"] = action });
            }
            JsonNode.DeepEquals(after, before).Should().BeTrue("only missing Reader actions are appended");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_an_already_correct_catalog
{
    private SurveyCatalog _catalog = null!;
    private SurveyCatalog.State _before = null!;
    private (
        DateTime Token,
        DateTime? ModifiedAt,
        string? ModifiedBy,
        DateTime CreatedAt,
        string? CreatedBy
    ) _auditBefore;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _catalog = new SurveyCatalog();
        await _catalog.PrepareAsync("6.1", oldCatalog: false);
        _before = await _catalog.SnapshotAsync();
        _auditBefore = await _catalog.AuditAsync();
    }

    [OneTimeTearDown]
    public async Task Drop() => await _catalog.Database.DropAsync();

    [Test]
    public async Task It_keeps_an_already_correct_policy_and_all_audits_unchanged()
    {
        _catalog.DeployOk();

        SurveyCatalog.State after = await _catalog.SnapshotAsync();
        after.Hierarchy.Should().Equal(_before.Hierarchy, "token and audits included");
        after.ClaimSets.Should().Equal(_before.ClaimSets);
        after.ResourceClaims.Should().Equal(_before.ResourceClaims);
        (await _catalog.AuditAsync()).Should().Be(_auditBefore);

        // A direct re-execution and a second deployer pass are no-ops as well.
        await _catalog.RunScriptDirectlyAsync();
        (await _catalog.SnapshotAsync()).Hierarchy.Should().Equal(_before.Hierarchy);
        _catalog.DeployOk();
        (await _catalog.SnapshotAsync()).Hierarchy.Should().Equal(_before.Hierarchy);
    }

    [Test]
    public async Task It_retains_a_case_variant_spelling_without_a_change()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
                SurveyCatalog
                    .ClaimSetsOf(SurveyCatalog.Domain(roots))
                    .Add(SurveyCatalog.Assignment("EDFIAPIPUBLISHERREADER", "Read", "ReadChanges"))
            );
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            catalog.DeployOk();

            (await catalog.SnapshotAsync()).Hierarchy.Should().Equal(before.Hierarchy);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_ds52_catalog
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_keeps_inherited_ds52_policy_unchanged(bool readOnlyCustomization)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("5.2", oldCatalog: false);
            if (readOnlyCustomization)
            {
                await catalog.MutateAsync(hierarchy =>
                {
                    JsonNode reader = SurveyCatalog.ReaderOf(
                        SurveyCatalog.Claim(hierarchy, SurveyCatalog.RelationshipBasedData)
                    )!;
                    reader["actions"] = new JsonArray(new JsonObject { ["name"] = "Read" });
                });
            }
            JsonArray roots = await catalog.RootsAsync();
            SurveyCatalog.ReaderOf(SurveyCatalog.Domain(roots)).Should().BeNull("DS 5.2 Reader is inherited");
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy);
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            (await catalog.AuditAsync()).Should().Be(auditBefore);
            before.Journal.Should().NotContain(SurveyCatalog.ScriptName);
            after.Journal.Count(s => s == SurveyCatalog.ScriptName).Should().Be(1);
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(SurveyCatalog.Reader);
            foreach (string leaf in SurveyCatalog.Leaves("5.2"))
            {
                reader[leaf]
                    .Should()
                    .Be(
                        readOnlyCustomization
                            ? "Read=NamespaceBased"
                            : "Read=NamespaceBased;ReadChanges=NamespaceBased",
                        leaf
                    );
            }
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_custom_policy
{
    private const string CustomSet = "DMS-1677 Custom Set";
    private const string CustomClaim = "http://example.org/identity/claims/custom/thing";

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_keeps_padded_defaults_distinct_from_exact_actions(bool hasExactLeafDefault)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject defaults = SurveyCatalog.DefaultFor("Read ", "NoFurtherAuthorizationRequired");
                if (hasExactLeafDefault)
                {
                    defaults["actions"]!
                        .AsArray()
                        .Add(SurveyCatalog.DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone());
                }

                SurveyCatalog.Claim(roots, SurveyCatalog.Leaves("6.1")[0])["defaultAuthorization"] = defaults;
            });
            JsonArray before = await catalog.RootsAsync();

            catalog.DeployOk();

            JsonNode
                .DeepEquals(SurveyCatalog.WithoutReader(await catalog.RootsAsync()), before)
                .Should()
                .BeTrue();
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))
                .Where(kv => SurveyCatalog.Leaves("6.1").Contains(kv.Key))
                .Should()
                .OnlyContain(kv => kv.Value == "Read=NamespaceBased;ReadChanges=NamespaceBased")
                .And.HaveCount(9);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_preserves_unrelated_custom_policy()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.ExecuteAsync(
                """INSERT INTO dmscs.ClaimSet (ClaimSetName, IsSystemReserved) VALUES (@Name, 0);""",
                new { Name = CustomSet }
            );
            await catalog.MutateAsync(roots =>
            {
                roots.Add(
                    new JsonObject
                    {
                        ["name"] = CustomClaim,
                        ["defaultAuthorization"] = SurveyCatalog.DefaultFor("Read", "NamespaceBased"),
                        ["claimSets"] = new JsonArray(SurveyCatalog.Assignment(CustomSet, "Read")),
                    }
                );
                SurveyCatalog
                    .ClaimSetsOf(SurveyCatalog.Claim(roots, "http://ed-fi.org/identity/claims/ed-fi/survey"))
                    .Add(SurveyCatalog.Assignment(CustomSet, "Read"));
                SurveyCatalog
                    .ClaimSetsOf(SurveyCatalog.Claim(roots, "http://ed-fi.org/identity/claims/ed-fi/student"))
                    .Add(SurveyCatalog.Assignment(CustomSet, "Read", "Update"));
            });
            JsonArray before = await catalog.RootsAsync();
            SortedDictionary<string, string> customBefore = await catalog.EffectiveAsync(CustomSet);
            SortedDictionary<string, string> namedBefore = await catalog.NamedPolicyAsync("6.1");
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            JsonNode.DeepEquals(SurveyCatalog.WithoutReader(after), before).Should().BeTrue();
            (await catalog.EffectiveAsync(CustomSet)).Should().Equal(customBefore);
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(namedBefore);
            (await catalog.SnapshotAsync()).ClaimSets.Should().Equal(stateBefore.ClaimSets);
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))[
                "http://ed-fi.org/identity/claims/ed-fi/survey"
            ]
                .Should()
                .Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_nonapplicable_catalog
{
    [TestCase(false, null)]
    [TestCase(true, null)]
    [TestCase(false, SurveyCatalog.Reader)]
    [TestCase(true, SurveyCatalog.Reader + " ")]
    public async Task It_preserves_a_custom_source_and_journals_once(bool hasSurveyDomain, string? readerName)
    {
        const string CustomSet = "Custom Reader";
        const string CustomResource = "http://example.org/identity/claims/custom/thing";
        SurveyCatalog catalog = new();
        string directory = Path.Combine(Path.GetTempPath(), $"dms1677_claims_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            JsonArray claimSets = new(
                new JsonObject { ["claimSetName"] = CustomSet, ["isSystemReserved"] = false }
            );
            if (readerName is not null)
            {
                claimSets.Add(new JsonObject { ["claimSetName"] = readerName, ["isSystemReserved"] = false });
            }

            JsonArray hierarchy = new(
                new JsonObject
                {
                    ["name"] = hasSurveyDomain ? SurveyCatalog.SurveyDomain : CustomResource,
                    ["defaultAuthorization"] = SurveyCatalog.DefaultFor(
                        "Read",
                        "NoFurtherAuthorizationRequired"
                    ),
                    ["claimSets"] = new JsonArray(SurveyCatalog.Assignment(CustomSet, "Read")),
                }
            );
            JsonObject source = new() { ["claimSets"] = claimSets, ["claimsHierarchy"] = hierarchy };
            await File.WriteAllTextAsync(Path.Combine(directory, "Claims.json"), source.ToJsonString());

            catalog.Database.DeployThrough(SurveyCatalog.Script - 1);
            (await catalog.Loader("6.1", directory).LoadInitialClaimsAsync())
                .Should()
                .BeOfType<ClaimsDataLoadResult.Success>();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> policyBefore = await catalog.EffectiveAsync(CustomSet);

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.EffectiveAsync(CustomSet)).Should().Equal(policyBefore);

            await catalog.RunScriptDirectlyAsync();
            catalog.DeployOk();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
            Directory.Delete(directory, recursive: true);
        }
    }
}

internal sealed record SurveyConflictCase(
    string Name,
    string Standard,
    bool OldCatalog,
    Func<SurveyCatalog, Task> Arrange,
    string Reason
);

[TestFixture]
public class Given_PublisherReaderSurvey_conflicting_policy
{
    private static string Leaf(string name) => $"http://ed-fi.org/identity/claims/ed-fi/{name}";

    private static SurveyConflictCase Case(
        string name,
        Action<JsonArray> mutate,
        string reason,
        string standard = "6.1"
    ) => new(name, standard, standard == "6.1", async catalog => await catalog.MutateAsync(mutate), reason);

    private static JsonObject Override(JsonObject assignment)
    {
        assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
            new JsonObject { ["name"] = "NoFurtherAuthorizationRequired" }
        );
        return assignment;
    }

    private static SurveyConflictCase[] AllCases() =>
        [
            Case(
                "root_override",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(Override(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read"))),
                "reader-override"
            ),
            Case(
                "root_write",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read", "Create")),
                "reader-action-unsupported"
            ),
            Case(
                "root_unknown_action",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Frobnicate")),
                "reader-action-unsupported"
            ),
            Case(
                "root_lower_case_action",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "read")),
                "reader-action-unsupported"
            ),
            Case(
                "root_duplicate_action",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read", "Read")),
                "reader-action-duplicate"
            ),
            Case(
                "root_padded_read",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read ", "ReadChanges")),
                "reader-action-unsupported"
            ),
            Case(
                "root_padded_read_changes",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Domain(roots))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read", "ReadChanges ")),
                "reader-action-unsupported"
            ),
            Case(
                "descendant_padded_action",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Claim(roots, Leaf("survey")))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read ")),
                "reader-effective-policy"
            ),
            Case(
                "descendant_distinct_padded_action",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Claim(roots, Leaf("survey")))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read", "Read ")),
                "reader-effective-policy"
            ),
            Case(
                "domain_padded_default_read",
                roots =>
                    SurveyCatalog.Domain(roots)["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Single(a => SurveyCatalog.NameOf(a) == "Read")!["name"] = "Read ",
                "domain-default-incompatible"
            ),
            Case(
                "domain_padded_default_read_changes",
                roots =>
                    SurveyCatalog.Domain(roots)["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Single(a => SurveyCatalog.NameOf(a) == "ReadChanges")!["name"] = "ReadChanges ",
                "domain-default-incompatible"
            ),
            Case(
                "domain_padded_default_strategy",
                roots =>
                    SurveyCatalog.Domain(roots)["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Single(a => SurveyCatalog.NameOf(a) == "Read")!["authorizationStrategies"]![0]![
                        "name"
                    ] = "NamespaceBased ",
                "domain-default-incompatible"
            ),
            Case(
                "descendant_padded_default_strategy",
                roots =>
                    SurveyCatalog.Claim(roots, Leaf("survey"))["defaultAuthorization"] =
                        SurveyCatalog.DefaultFor("Read", "NamespaceBased "),
                "reader-effective-policy"
            ),
            Case(
                "descendant_padded_override_strategy",
                roots =>
                {
                    JsonObject assignment = SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read");
                    assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                        new JsonObject { ["name"] = "NamespaceBased " }
                    );
                    SurveyCatalog.ClaimSetsOf(SurveyCatalog.Claim(roots, Leaf("survey"))).Add(assignment);
                },
                "reader-effective-policy"
            ),
            Case(
                "padded_actions_key_cannot_hide_a_write",
                roots =>
                {
                    JsonObject assignment = SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read", "Create");
                    assignment["actions "] = new JsonArray(new JsonObject { ["name"] = "ReadChanges" });
                    SurveyCatalog.ClaimSetsOf(SurveyCatalog.Domain(roots)).Add(assignment);
                },
                "reader-action-unsupported"
            ),
            Case(
                "padded_override_key_does_not_supply_a_strategy",
                roots =>
                {
                    JsonObject assignment = SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read");
                    assignment["actions"]![0]!["authorizationStrategyOverrides "] = new JsonArray(
                        new JsonObject { ["name"] = "NamespaceBased" }
                    );
                    JsonObject leaf = SurveyCatalog.Claim(roots, Leaf("survey"));
                    leaf["defaultAuthorization"] = SurveyCatalog.DefaultFor(
                        "Read",
                        "NoFurtherAuthorizationRequired"
                    );
                    SurveyCatalog.ClaimSetsOf(leaf).Add(assignment);
                },
                "reader-effective-policy"
            ),
            Case(
                "duplicate_reader_assignment",
                roots =>
                {
                    JsonArray sets = SurveyCatalog.ClaimSetsOf(SurveyCatalog.Domain(roots));
                    sets.Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Read"));
                    sets.Add(SurveyCatalog.Assignment("edfiapipublisherreader", "ReadChanges"));
                },
                "reader-assignment-duplicate"
            ),
            Case(
                "descendant_default_defeats_namespace",
                roots =>
                    SurveyCatalog.Claim(roots, Leaf("survey"))["defaultAuthorization"] =
                        SurveyCatalog.DefaultFor("Read", "NoFurtherAuthorizationRequired"),
                "reader-effective-policy"
            ),
            Case(
                "descendant_reader_write_grant",
                roots =>
                    SurveyCatalog
                        .ClaimSetsOf(SurveyCatalog.Claim(roots, Leaf("surveySection")))
                        .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Create")),
                "reader-effective-policy"
            ),
            Case(
                "domain_default_not_namespace",
                roots =>
                    SurveyCatalog.Domain(roots)["defaultAuthorization"] = SurveyCatalog.DefaultFor(
                        "Read",
                        "RelationshipsWithEdOrgsAndPeople"
                    ),
                "domain-default-incompatible"
            ),
            Case(
                "domain_duplicated",
                roots => roots.Add(JsonNode.Parse(SurveyCatalog.Domain(roots).ToJsonString())),
                "survey-domain-duplicate"
            ),
            Case(
                "domain_unexpected_placement",
                roots =>
                {
                    JsonObject domain = SurveyCatalog.Domain(roots);
                    roots.Remove(domain);
                    JsonObject host = SurveyCatalog.Claim(roots, Leaf("student"));
                    host["claims"] = new JsonArray(domain);
                },
                "survey-domain-placement"
            ),
            new SurveyConflictCase(
                "reader_catalog_duplicated_by_case",
                "6.1",
                true,
                async catalog =>
                    await catalog.ExecuteAsync(
                        """
                        ALTER TABLE dmscs.ClaimSet DROP CONSTRAINT UX_ClaimSet_ClaimSetName;
                        INSERT INTO dmscs.ClaimSet (ClaimSetName, IsSystemReserved) VALUES (N'edfiapipublisherreader', 0);
                        """
                    ),
                "reader-catalog-duplicate"
            ),
            // Inconsistent or malformed stored catalogs (M07).
            Case(
                "claimSets_is_null",
                roots => SurveyCatalog.Domain(roots)["claimSets"] = null,
                "malformed-policy"
            ),
            Case(
                "named_assignment_actions_is_a_string",
                roots => SurveyCatalog.ClaimSetsOf(SurveyCatalog.Domain(roots))[0]!["actions"] = "Read",
                "malformed-policy"
            ),
            Case(
                "claims_is_a_scalar_elsewhere",
                roots => SurveyCatalog.Claim(roots, Leaf("student"))["claims"] = 5,
                "claims-not-array"
            ),
            new SurveyConflictCase(
                "multiple_hierarchy_rows",
                "6.1",
                true,
                async catalog =>
                    await catalog.ExecuteAsync(
                        """INSERT INTO dmscs.ClaimsHierarchy (Hierarchy) VALUES (N'[]');"""
                    ),
                "multiple-hierarchies"
            ),
            new SurveyConflictCase(
                "no_hierarchy_in_a_populated_catalog",
                "6.1",
                true,
                async catalog => await catalog.ExecuteAsync("""DELETE FROM dmscs.ClaimsHierarchy;"""),
                "hierarchy-missing"
            ),
            new SurveyConflictCase(
                "empty_hierarchy_array_in_a_populated_catalog",
                "6.1",
                true,
                async catalog =>
                    await catalog.ExecuteAsync("""UPDATE dmscs.ClaimsHierarchy SET Hierarchy = N'[]';"""),
                "hierarchy-empty"
            ),
            new SurveyConflictCase(
                "hierarchy_is_not_json",
                "6.1",
                true,
                async catalog =>
                    await catalog.ExecuteAsync(
                        """UPDATE dmscs.ClaimsHierarchy SET Hierarchy = N'not json';"""
                    ),
                "hierarchy-invalid-json"
            ),
            new SurveyConflictCase(
                "hierarchy_is_an_object",
                "6.1",
                true,
                async catalog =>
                    await catalog.ExecuteAsync("""UPDATE dmscs.ClaimsHierarchy SET Hierarchy = N'{}';"""),
                "hierarchy-not-array"
            ),
        ];

    public static IEnumerable<TestCaseData> Cases() =>
        AllCases().Select(c => new TestCaseData(c.Name).SetName(c.Name));

    [TestCaseSource(nameof(Cases))]
    public async Task It_rejects_conflicting_policy_without_mutation(string caseName)
    {
        SurveyConflictCase scenario = AllCases().Single(c => c.Name == caseName);
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync(scenario.Standard, scenario.OldCatalog);
            await scenario.Arrange(catalog);
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            string error = SurveyCatalog.ErrorText(catalog.Deploy());

            error.Should().Contain(SurveyCatalog.ScriptIdentity).And.Contain(scenario.Reason);
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().NotContain(SurveyCatalog.ScriptName);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_application_name_equivalence
{
    [Test]
    public async Task It_uses_application_name_equivalence()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            string[] lookalikes = ["EdFiAPIPublisherReader ", "EdFiAPIPublisherReadér"];
            await catalog.MutateAsync(roots =>
            {
                JsonArray sets = SurveyCatalog.ClaimSetsOf(SurveyCatalog.Domain(roots));
                foreach (string lookalike in lookalikes)
                {
                    sets.Add(SurveyCatalog.Assignment(lookalike, "Create"));
                }
            });
            JsonArray before = await catalog.RootsAsync();

            catalog.DeployOk();

            JsonArray sets = SurveyCatalog.ClaimSetsOf(SurveyCatalog.Domain(await catalog.RootsAsync()));
            foreach (string lookalike in lookalikes)
            {
                JsonNode kept = sets.Single(c => SurveyCatalog.NameOf(c) == lookalike)!;
                kept["actions"]!.AsArray().Should().ContainSingle().Which!["name"]!
                    .GetValue<string>()
                    .Should()
                    .Be("Create");
            }

            sets.Single(c => SurveyCatalog.NameOf(c) == SurveyCatalog.Reader)!["actions"]!
                .AsArray()
                .Select(a => a!["name"]!.GetValue<string>())
                .Should()
                .Equal("Read", "ReadChanges");
            sets.Count.Should().Be(SurveyCatalog.ClaimSetsOf(SurveyCatalog.Domain(before)).Count + 1);
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))
                .Where(kv => SurveyCatalog.Leaves("6.1").Contains(kv.Key))
                .Should()
                .OnlyContain(kv => kv.Value == "Read=NamespaceBased;ReadChanges=NamespaceBased");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_fresh_database
{
    [TestCase("6.1")]
    [TestCase("5.2")]
    public async Task It_leaves_empty_catalog_initialization_to_the_source(string standard)
    {
        SurveyCatalog catalog = new();
        try
        {
            catalog.Database.DeployThrough(SurveyCatalog.Script);

            SurveyCatalog.State state = await catalog.SnapshotAsync();
            state.Hierarchy.Should().BeEmpty();
            state.ClaimSets.Should().BeEmpty();
            state.Journal.Should().Contain(SurveyCatalog.ScriptName);

            (await catalog.Loader(standard).LoadInitialClaimsAsync())
                .Should()
                .BeOfType<ClaimsDataLoadResult.Success>();

            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(SurveyCatalog.Reader);
            foreach (string leaf in SurveyCatalog.Leaves(standard))
            {
                reader[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
            }
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_writer_holding_the_old_token
{
    [Test]
    public async Task It_rejects_a_writer_holding_the_pre_upgrade_token()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            ClaimsHierarchyRepository repository = catalog.HierarchyRepository();
            var held = (await repository.GetClaimsHierarchy())
                .Should()
                .BeOfType<ClaimsHierarchyGetResult.Success>()
                .Subject;
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            (await repository.SaveClaimsHierarchy(held.Claims, held.LastModifiedDate))
                .Should()
                .BeOfType<ClaimsHierarchySaveResult.FailureMultiUserConflict>();

            var auditAfter = await catalog.AuditAsync();
            auditAfter.Token.Should().BeAfter(held.LastModifiedDate);
            auditAfter.CreatedAt.Should().Be(auditBefore.CreatedAt);
            auditAfter.CreatedBy.Should().Be(auditBefore.CreatedBy);
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))[
                "http://ed-fi.org/identity/claims/ed-fi/survey"
            ]
                .Should()
                .Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_concurrent_writer
{
    private static async Task WaitUntilBlockedAsync(SurveyCatalog catalog, Task deployment)
    {
        await using SqlConnection observer = await catalog.OpenAsync();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        while (true)
        {
            deployment.IsCompleted.Should().BeFalse("the deployment must be waiting for the writer's lock");
            int waiting = await observer.ExecuteScalarAsync<int>(
                """
                SELECT COUNT(*) FROM sys.dm_exec_requests
                WHERE database_id = DB_ID() AND wait_type LIKE N'LCK%' AND session_id <> @@SPID;
                """
            );
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(10, timeout.Token);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_a_concurrent_committed_unrelated_change(bool conflicting)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            JsonArray committed = await catalog.RootsAsync();
            const string UnrelatedClaim = "http://example.org/identity/claims/custom/concurrent";
            committed.Add(new JsonObject { ["name"] = UnrelatedClaim });
            if (conflicting)
            {
                SurveyCatalog
                    .ClaimSetsOf(SurveyCatalog.Domain(committed))
                    .Add(SurveyCatalog.Assignment(SurveyCatalog.Reader, "Create"));
            }

            await using SqlConnection writer = await catalog.OpenAsync();
            await using DbTransaction transaction = await writer.BeginTransactionAsync();
            await writer.ExecuteAsync(
                """UPDATE dmscs.ClaimsHierarchy SET Hierarchy = @Hierarchy;""",
                new { Hierarchy = committed.ToJsonString() },
                transaction
            );

            Task<DatabaseDeployResult> deployment = Task.Run(catalog.Deploy);
            await WaitUntilBlockedAsync(catalog, deployment);
            await transaction.CommitAsync();
            DatabaseDeployResult result = await deployment;

            JsonArray after = await catalog.RootsAsync();
            SurveyCatalog.AllClaims(after).Should().Contain(c => SurveyCatalog.NameOf(c) == UnrelatedClaim);
            if (conflicting)
            {
                SurveyCatalog.ErrorText(result).Should().Contain("reader-action-unsupported");
                JsonNode
                    .DeepEquals(after, committed)
                    .Should()
                    .BeTrue("a rolled-back migration leaves no partial data");
                (await catalog.Database.JournalAsync()).Should().NotContain(SurveyCatalog.ScriptName);
            }
            else
            {
                result.Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();
                SurveyCatalog.ReaderOf(SurveyCatalog.Domain(after))!["actions"]!
                    .AsArray()
                    .Select(a => a!["name"]!.GetValue<string>())
                    .Should()
                    .Equal("Read", "ReadChanges");
            }
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_failing_statement
{
    [Test]
    public async Task It_rolls_back_failed_patches_and_retries_once()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            await catalog.ExecuteAsync(
                """
                CREATE TRIGGER dmscs.TR_dms1677_inject_failure ON dmscs.ClaimsHierarchy AFTER UPDATE AS
                BEGIN THROW 50001, N'dms1677 injected failure', 1; END;
                """
            );

            SurveyCatalog.ErrorText(catalog.Deploy()).Should().Contain("injected failure");
            SurveyCatalog.State failed = await catalog.SnapshotAsync();
            failed.Hierarchy.Should().Equal(before.Hierarchy);
            failed.Journal.Should().NotContain(SurveyCatalog.ScriptName);

            await catalog.ExecuteAsync("""DROP TRIGGER dmscs.TR_dms1677_inject_failure;""");

            catalog.DeployOk();
            SurveyCatalog.State retried = await catalog.SnapshotAsync();
            retried.Journal.Count(s => s == SurveyCatalog.ScriptName).Should().Be(1);
            SurveyCatalog
                .ClaimSetsOf(SurveyCatalog.Domain(await catalog.RootsAsync()))
                .Count(c => SurveyCatalog.NameOf(c) == SurveyCatalog.Reader)
                .Should()
                .Be(1);

            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Hierarchy.Should().Equal(retried.Hierarchy, "replay is a no-op");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_source_replacement
{
    [Test]
    public async Task It_documents_source_replacement_semantics()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            catalog.DeployOk();
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))
                .Should()
                .ContainKey(SurveyCatalog.Leaves("6.1")[0]);
            SortedDictionary<string, string> named = await catalog.NamedPolicyAsync("6.1");
            SortedDictionary<string, string> readerAfterUpgrade = await catalog.EffectiveAsync(
                SurveyCatalog.Reader
            );

            var loader = catalog.Loader("6.1");
            ClaimsDocument corrected = catalog.Provider("6.1").GetClaimsDocumentNodes();
            JsonArray oldHierarchy = SurveyCatalog.WithoutReader(
                JsonNode.Parse(corrected.ClaimsHierarchyNode.ToJsonString())!.AsArray()
            );
            ClaimsDocument oldSource = new(
                JsonNode.Parse(corrected.ClaimSetsNode.ToJsonString())!,
                oldHierarchy
            );

            // A wholesale replacement from an old source undoes the one-time correction.
            (await loader.UpdateClaimsAsync(oldSource)).Should().BeOfType<ClaimsDataLoadResult.Success>();
            (await catalog.EffectiveAsync(SurveyCatalog.Reader))
                .Keys.Should()
                .NotIntersectWith(SurveyCatalog.Leaves("6.1"));
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(named);

            // The corrected source restores the exact Reader policy with no forced normalization.
            (await loader.UpdateClaimsAsync(corrected)).Should().BeOfType<ClaimsDataLoadResult.Success>();
            (await catalog.EffectiveAsync(SurveyCatalog.Reader)).Should().Equal(readerAfterUpgrade);
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(named);
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(SurveyCatalog.Reader);
            foreach (string leaf in SurveyCatalog.Leaves("6.1"))
            {
                reader[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
            }
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}
