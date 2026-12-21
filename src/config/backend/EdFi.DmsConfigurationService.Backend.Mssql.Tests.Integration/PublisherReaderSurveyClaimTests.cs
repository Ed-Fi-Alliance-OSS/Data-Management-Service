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
using EdFi.DmsConfigurationService.Claims;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static EdFi.DmsConfigurationService.Backend.Tests.Unit.Helpers.PublisherReaderSurveyPolicy;

namespace EdFi.DmsConfigurationService.Backend.Mssql.Tests.Integration;

/// <summary>
/// An isolated catalog for the DMS-1677 Reader survey upgrade. An old catalog is reproduced by
/// loading the embedded claims through script 42 and removing only the Reader assignment from the
/// DS 6.1 survey domain, which is what a pre-fix load left behind.
/// </summary>
internal sealed class SurveyCatalog
{
    public const int Script = 43;
    public const string ScriptName =
        "EdFi.DmsConfigurationService.Backend.Mssql.Deploy.Scripts.0043_Add_APIPublisherReader_Survey_Reads.sql";
    public const string ScriptIdentity = "0043_Add_APIPublisherReader_Survey_Reads";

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

    public async Task RunScriptDirectlyAsync()
    {
        await using SqlConnection connection = await OpenAsync();
        string sql = new Deploy.SurveyReaderMigration().ProvideScript(() => connection.CreateCommand());
        await connection.ExecuteAsync(sql);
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
        _readerBefore = await _catalog.EffectiveAsync(Reader);

        _catalog.DeployOk();

        _after = await _catalog.SnapshotAsync();
        _rootsAfter = await _catalog.RootsAsync();
        _auditAfter = await _catalog.AuditAsync();
        _namedAfter = await _catalog.NamedPolicyAsync("6.1");
        _readerAfter = await _catalog.EffectiveAsync(Reader);
    }

    [OneTimeTearDown]
    public async Task Drop() => await _catalog.Database.DropAsync();

    [Test]
    public void It_starts_from_a_catalog_whose_Reader_cannot_read_surveys()
    {
        foreach (string leaf in Leaves("6.1"))
        {
            _readerBefore.Should().NotContainKey(leaf);
        }
    }

    [Test]
    public void It_adds_only_Read_and_ReadChanges_with_namespace_defaults()
    {
        JsonObject domain = Domain(_rootsAfter);
        JsonNode reader = ReaderOf(domain)!;
        reader.Should().NotBeNull();
        reader["actions"]!
            .AsArray()
            .Select(a => a!["name"]!.GetValue<string>())
            .Should()
            .Equal("Read", "ReadChanges");
        reader["actions"]!.AsArray().OfType<JsonObject>().Should().OnlyContain(a => a.Count == 1);

        foreach (string leaf in Leaves("6.1"))
        {
            _readerAfter[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
        }

        // Equal to the pre-upgrade document once the one new grant is removed.
        JsonArray withoutNewGrant = WithoutReader(_rootsAfter);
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

// The migration holds one transaction across its commands. On a MARS connection, SQL Server rolls
// back a transaction still open when its batch ends, so the deployer must not use MARS.
[TestFixture]
public class Given_PublisherReaderSurvey_a_MARS_enabled_connection_string
{
    [Test]
    public async Task It_applies_the_upgrade_and_journals_it_once()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            string marsConnectionString = new SqlConnectionStringBuilder(catalog.Database.ConnectionString)
            {
                MultipleActiveResultSets = true,
            }.ConnectionString;

            DatabaseDeployResult result = new Deploy.DatabaseDeploy
            {
                ScriptFilter = name => JobUpgradeTestDatabase.ScriptNumber(name) <= SurveyCatalog.Script,
            }.DeployDatabase(marsConnectionString);

            if (result is DatabaseDeployResult.DatabaseDeployFailure failure)
            {
                Assert.Fail($"Deploy failed: {failure.Error}");
            }
            JsonArray rootsAfter = await catalog.RootsAsync();
            ReaderOf(Domain(rootsAfter))!["actions"]!
                .AsArray()
                .Select(a => a!["name"]!.GetValue<string>())
                .Should()
                .Equal("Read", "ReadChanges");
            JsonNode.DeepEquals(WithoutReader(rootsAfter), rootsBefore).Should().BeTrue();
            (await catalog.SnapshotAsync())
                .Journal.Should()
                .Equal(before.Journal.Append(SurveyCatalog.ScriptName));
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_partial_root_assignment
{
    public static IEnumerable<TestCaseData> Cases()
    {
        yield return new TestCaseData(new[] { "Read" }, Reader).SetName("only_Read");
        yield return new TestCaseData(new[] { "ReadChanges" }, Reader).SetName("only_ReadChanges");
        yield return new TestCaseData(new[] { "read" }, Reader).SetName("partial_lowercase_Read");
        yield return new TestCaseData(new[] { "readChanges" }, Reader).SetName(
            "partial_lowercase_ReadChanges"
        );
        yield return new TestCaseData(Array.Empty<string>(), Reader).SetName("empty_actions");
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
            {
                JsonObject domain = Domain(roots);
                ClaimSetsOf(domain).Add(Assignment(EdFiName, existing));
                foreach (string action in existing.Where(a => a is not ("Read" or "ReadChanges")))
                {
                    JsonArray defaults = domain["defaultAuthorization"]!["actions"]!.AsArray();
                    JsonNode canonicalDefault = defaults.Single(a =>
                        NameOf(a) == SurveyReaderPolicy.CanonicalActionName(action)
                    )!;
                    defaults.Remove(canonicalDefault);
                    defaults.Add(DefaultFor(action, "NamespaceBased")["actions"]![0]!.DeepClone());
                }
            });
            JsonArray before = await catalog.RootsAsync();
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            JsonNode reader = ClaimSetsOf(Domain(after))
                .Single(c => string.Equals(NameOf(c), Reader, StringComparison.OrdinalIgnoreCase))!;
            reader["name"]!.GetValue<string>().Should().Be(EdFiName, "the existing spelling is kept");

            string[] names = [.. reader["actions"]!.AsArray().Select(a => a!["name"]!.GetValue<string>())];
            names
                .Select(SurveyReaderPolicy.CanonicalActionName)
                .Should()
                .BeEquivalentTo("Read", "ReadChanges");
            names
                .Take(existing.Length)
                .Should()
                .Equal(existing, "existing action objects and order are retained");
            names.Should().OnlyHaveUniqueItems();

            var auditAfter = await catalog.AuditAsync();
            auditAfter.Token.Should().BeAfter(auditBefore.Token);
            string expectedPolicy = string.Join(
                ";",
                names.Order(StringComparer.Ordinal).Select(a => $"{a}=NamespaceBased")
            );
            (await catalog.EffectiveAsync(Reader))
                .Where(kv => Leaves("6.1").Contains(kv.Key))
                .Should()
                .OnlyContain(kv => kv.Value == expectedPolicy)
                .And.HaveCount(9);
            JsonNode expectedReader = ClaimSetsOf(Domain(before))
                .Single(c => string.Equals(NameOf(c), Reader, StringComparison.OrdinalIgnoreCase))!;
            foreach (
                string action in new[] { "Read", "ReadChanges" }.Except(
                    existing,
                    StringComparer.InvariantCultureIgnoreCase
                )
            )
            {
                expectedReader["actions"]!.AsArray().Add(new JsonObject { ["name"] = action });
            }
            JsonNode.DeepEquals(after, before).Should().BeTrue("only missing Reader actions are appended");
            SurveyCatalog.State completed = await catalog.SnapshotAsync();
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync())
                .Should()
                .BeEquivalentTo(completed, "replay preserves action objects and audits");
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

    [TestCase(false, "NamespaceBased", true)]
    [TestCase(true, "NamespaceBased", true)]
    [TestCase(false, "NoFurtherAuthorizationRequired", false)]
    [TestCase(true, "NoFurtherAuthorizationRequired", false)]
    public async Task It_evaluates_actions_across_DMS_equivalent_resource_claims(
        bool reparented,
        string aliasStrategy,
        bool compatible
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            string resource = Leaves("6.1")[0];
            string alias = resource.ToUpperInvariant();
            await catalog.MutateAsync(roots =>
            {
                foreach (string name in Leaves("6.1"))
                {
                    ClaimSetsOf(Claim(roots, name)).Add(Assignment(Reader, "Read", "ReadChanges"));
                }
                if (reparented)
                {
                    ReparentSurveyResource(roots, resource);
                }
                JsonObject primary = Claim(roots, resource);
                ReaderOf(primary)!["actions"] = Assignment(Reader, "Read")["actions"]!.DeepClone();
                JsonObject duplicate = primary.DeepClone().AsObject();
                duplicate["name"] = alias;
                ReaderOf(duplicate)!["actions"] = Assignment(Reader, "ReadChanges")["actions"]!.DeepClone();
                duplicate["defaultAuthorization"] = DefaultFor("ReadChanges", aliasStrategy);
                primary.Parent!.AsArray().Add(duplicate);
            });
            var policyBefore = await catalog.EffectiveAsync(Reader);
            policyBefore[resource].Should().Be("Read=NamespaceBased");
            policyBefore[alias].Should().Be($"ReadChanges={aliasStrategy}");
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            var auditBefore = await catalog.AuditAsync();

            if (!compatible)
            {
                ErrorText(catalog.Deploy()).Should().Contain("reader-effective-policy");
                (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
                return;
            }

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.AuditAsync()).Should().Be(auditBefore);
            (await catalog.EffectiveAsync(Reader)).Should().Equal(policyBefore);
            await catalog.RunScriptDirectlyAsync();
            catalog.DeployOk();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_retains_a_case_variant_spelling_without_a_change()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
                ClaimSetsOf(Domain(roots)).Add(Assignment("EDFIAPIPUBLISHERREADER", "Read", "ReadChanges"))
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
public class Given_PublisherReaderSurvey_DMS_equivalent_catalog_names
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_rejects_Unicode_Reader_collisions_before_editing_or_journaling(bool alreadyCorrect)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: !alreadyCorrect);
            await catalog.ExecuteAsync(
                """
                ALTER TABLE dmscs.ClaimSet DROP CONSTRAINT UX_ClaimSet_ClaimSetName;
                ALTER TABLE dmscs.ClaimSet ALTER COLUMN ClaimSetName NVARCHAR(256) COLLATE Latin1_General_100_BIN2 NOT NULL;
                ALTER TABLE dmscs.ClaimSet ADD CONSTRAINT UX_ClaimSet_ClaimSetName UNIQUE (ClaimSetName);
                """
            );
            await catalog.ExecuteAsync(
                """INSERT INTO dmscs.ClaimSet (ClaimSetName, IsSystemReserved) VALUES (@Name, 0);""",
                new { Name = "EdFiAPI\u00adPublisherReader" }
            );
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            ErrorText(catalog.Deploy()).Should().Contain("reader-catalog-duplicate");

            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_case_variant_extension_access
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_compares_effective_extension_actions_and_strategies(bool changesStrategy)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject leaf = AddCustomDomainLeaf(roots);
                JsonObject assignment = Assignment(Reader, "read", "readChanges");
                foreach (JsonObject action in assignment["actions"]!.AsArray().OfType<JsonObject>())
                {
                    action["authorizationStrategyOverrides"] = new JsonArray(
                        new JsonObject { ["name"] = "NamespaceBased" }
                    );
                }
                ClaimSetsOf(leaf).Add(assignment);
                if (changesStrategy)
                {
                    // The new canonical Read would pick a different, closer default.
                    leaf["defaultAuthorization"] = DefaultFor("Read", "NoFurtherAuthorizationRequired");
                }
            });
            JsonArray before = await catalog.RootsAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);

            catalog.DeployOk();

            if (changesStrategy)
            {
                // The domain grant would change the extension's Read strategy, so the shipped survey
                // leaves are granted directly and the extension keeps its policy.
                AssertSurveyLeafGrants(
                    before,
                    await catalog.RootsAsync(),
                    readerBefore,
                    await catalog.EffectiveAsync(Reader)
                );
            }
            else
            {
                JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), before).Should().BeTrue();
                string extension = (await catalog.EffectiveAsync(Reader))[CustomDomainLeaf];
                string[][] operations = extension.Split(';').Select(a => a.Split('=')).ToArray();
                operations
                    .Select(a => a[0].ToUpperInvariant())
                    .Distinct()
                    .Should()
                    .BeEquivalentTo("READ", "READCHANGES");
                operations.Select(a => a[1]).Should().OnlyContain(s => s == "NamespaceBased");
            }
            SurveyCatalog.State completed = await catalog.SnapshotAsync();
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(completed);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_an_extension_leaf_under_the_domain
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_grants_the_survey_leaves_directly_and_keeps_the_extension_policy(bool partialGrant)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject leaf = AddCustomDomainLeaf(roots);
                if (partialGrant)
                {
                    ClaimSetsOf(leaf).Add(Assignment(Reader, "Read"));
                }
            });
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);
            SortedDictionary<string, string> namedBefore = await catalog.NamedPolicyAsync("6.1");
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            AssertSurveyLeafGrants(
                rootsBefore,
                await catalog.RootsAsync(),
                readerBefore,
                await catalog.EffectiveAsync(Reader)
            );
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(namedBefore);
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            var auditAfter = await catalog.AuditAsync();
            auditAfter.Token.Should().BeAfter(auditBefore.Token);
            auditAfter.ModifiedBy.Should().Be(SurveyCatalog.ScriptIdentity);
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    // Survey-leaf grants take defaults from each leaf's lineage, so the domain's own defaults are
    // checked only when the domain is edited. Without any namespace default, the upgrade still fails.
    [TestCase(true)]
    [TestCase(false)]
    public async Task It_checks_survey_leaf_defaults_instead_of_the_domain_default(bool leavesHaveDefaults)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                AddCustomDomainLeaf(roots);
                JsonArray defaults = Domain(roots)["defaultAuthorization"]!["actions"]!.AsArray();
                defaults.Remove(defaults.Single(a => NameOf(a) == "ReadChanges"));
                if (leavesHaveDefaults)
                {
                    foreach (string leaf in Leaves("6.1"))
                    {
                        Claim(roots, leaf)["defaultAuthorization"] = new JsonObject
                        {
                            ["actions"] = new JsonArray(
                                DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                                DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                            ),
                        };
                    }
                }
            });
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);

            if (!leavesHaveDefaults)
            {
                string error = ErrorText(catalog.Deploy());
                error
                    .Should()
                    .Contain("reader-effective-policy")
                    .And.NotContain("domain-default-incompatible");
                (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
                return;
            }

            catalog.DeployOk();

            AssertSurveyLeafGrants(
                rootsBefore,
                await catalog.RootsAsync(),
                readerBefore,
                await catalog.EffectiveAsync(Reader)
            );
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_adds_only_the_missing_actions_to_existing_Reader_grants(bool domainGrant)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                AddCustomDomainLeaf(roots);
                // A partial Reader grant already exists on the domain or on one survey leaf.
                JsonObject granted = domainGrant ? Domain(roots) : Claim(roots, Leaves("6.1")[0]);
                ClaimSetsOf(granted).Add(Assignment(Reader, "Read"));
            });
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);

            catalog.DeployOk();

            // The domain is unchanged. Each survey leaf gets only the actions it does not already
            // receive: its existing Reader assignment is completed, otherwise a new one is added.
            string[] leaves = Leaves("6.1");
            JsonArray expected = JsonNode.Parse(rootsBefore.ToJsonString())!.AsArray();
            foreach (string leaf in leaves)
            {
                JsonObject claim = Claim(expected, leaf);
                if (ReaderOf(claim) is JsonObject own)
                {
                    own["actions"]!.AsArray().Add(new JsonObject { ["name"] = "ReadChanges" });
                }
                else
                {
                    JsonObject added = domainGrant
                        ? Assignment(Reader, "ReadChanges")
                        : Assignment(Reader, "Read", "ReadChanges");
                    ClaimSetsOf(claim).Add(added);
                }
            }
            JsonArray rootsAfter = await catalog.RootsAsync();
            JsonNode.DeepEquals(rootsAfter, expected).Should().BeTrue(rootsAfter.ToJsonString());
            SortedDictionary<string, string> readerAfter = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in leaves)
            {
                readerAfter[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
            }
            readerAfter
                .Where(p => !leaves.Contains(p.Key))
                .Should()
                .Equal(readerBefore.Where(p => !leaves.Contains(p.Key)));
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    // A Reader override on the domain blocks only an edit of the domain. When the survey leaves are
    // granted instead, the domain keeps its override and the effective-policy check decides.
    [TestCase(true)]
    [TestCase(false)]
    public async Task It_rejects_a_domain_Reader_override_only_when_the_domain_is_edited(
        bool namespaceOverride
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                AddCustomDomainLeaf(roots);
                JsonObject assignment = Assignment(Reader, "Read");
                assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = namespaceOverride ? "NamespaceBased" : "NoFurtherAuthorizationRequired",
                    }
                );
                ClaimSetsOf(Domain(roots)).Add(assignment);
            });
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);

            if (!namespaceOverride)
            {
                string error = ErrorText(catalog.Deploy());
                error.Should().Contain("reader-effective-policy").And.NotContain("reader-override");
                (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
                return;
            }

            catalog.DeployOk();

            // The domain, with its override, is unchanged; each survey leaf gains only ReadChanges.
            string[] leaves = Leaves("6.1");
            JsonArray expected = JsonNode.Parse(rootsBefore.ToJsonString())!.AsArray();
            foreach (string leaf in leaves)
            {
                ClaimSetsOf(Claim(expected, leaf)).Add(Assignment(Reader, "ReadChanges"));
            }
            JsonArray rootsAfter = await catalog.RootsAsync();
            JsonNode.DeepEquals(rootsAfter, expected).Should().BeTrue(rootsAfter.ToJsonString());
            SortedDictionary<string, string> readerAfter = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in leaves)
            {
                readerAfter[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", leaf);
            }
            readerAfter
                .Where(p => !leaves.Contains(p.Key))
                .Should()
                .Equal(readerBefore.Where(p => !leaves.Contains(p.Key)));
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_custom_Reader_identity
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_never_adds_access_to_a_non_reserved_Reader(bool partialGrant)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.ExecuteAsync(
                """UPDATE dmscs.ClaimSet SET IsSystemReserved = 0 WHERE ClaimSetName = @Reader;""",
                new { Reader }
            );
            if (partialGrant)
            {
                await catalog.MutateAsync(roots =>
                    ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "Read"))
                );
            }
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> policyBefore = await catalog.EffectiveAsync(Reader);

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "including token and audit fields");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.EffectiveAsync(Reader)).Should().Equal(policyBefore);
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_reduced_nested_catalog
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_leaves_the_inherited_policy_unchanged_and_journals_once(bool alreadyCorrect)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: !alreadyCorrect);
            await catalog.MutateAsync(roots =>
            {
                foreach (string name in Leaves("6.1").Except(Leaves("5.2")))
                {
                    JsonObject resource = Claim(roots, name);
                    resource.Parent!.AsArray().Remove(resource);
                }
                JsonObject domain = Domain(roots);
                roots.Remove(domain);
                JsonObject parent = Claim(roots, RelationshipBasedData);
                ClaimSetsOf(parent).Remove(ReaderOf(parent));
                parent["claims"]!.AsArray().Add(domain);
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> policyBefore = await catalog.EffectiveAsync(Reader);

            // A nested domain is never patched: its policy, whatever it is, stays as configured.
            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "including token and audit fields");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            SortedDictionary<string, string> policy = await catalog.EffectiveAsync(Reader);
            policy.Should().Equal(policyBefore);
            foreach (string leaf in Leaves("6.1").Intersect(Leaves("5.2")))
            {
                if (alreadyCorrect)
                {
                    policy[leaf].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
                }
                else
                {
                    policy.Should().NotContainKey(leaf);
                }
            }
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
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
    public async Task It_preserves_identifiable_ds52_policy_with_a_root_domain(bool explicitTpdmGrants)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("5.2", oldCatalog: false);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                domain.Parent!.AsArray().Remove(domain);
                roots.Add(domain);
                ClaimSetsOf(domain).Add(Assignment(Reader, "Read"));
                if (explicitTpdmGrants)
                {
                    foreach (string name in Leaves("5.2").Where(n => n.Contains("/tpdm/")))
                    {
                        ClaimSetsOf(Claim(roots, name)).Add(Assignment(Reader, "Read", "ReadChanges"));
                    }
                }
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            var policyBefore = await catalog.EffectiveAsync(Reader);
            foreach (string name in Leaves("5.2").Where(n => !n.Contains("/tpdm/")))
            {
                policyBefore[name].Should().Be("Read=NamespaceBased");
            }
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.AuditAsync()).Should().Be(auditBefore);
            (await catalog.EffectiveAsync(Reader)).Should().Equal(policyBefore);
            await catalog.RunScriptDirectlyAsync();
            catalog.DeployOk();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    // Without both optional tpdm survey claims, and with no DS 6.1-only survey claim, the catalog
    // cannot be identified as DS 6.1. Wherever its domain is placed, its read-only policy is kept.
    [TestCase("root")]
    [TestCase("custom")]
    public async Task It_preserves_an_unidentified_read_only_policy_at_any_placement(string placement)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("5.2", oldCatalog: false);
            await catalog.MutateAsync(roots =>
            {
                foreach (string name in Leaves("5.2").Where(n => n.Contains("/tpdm/")))
                {
                    JsonObject resource = Claim(roots, name);
                    resource.Parent!.AsArray().Remove(resource);
                }
                JsonObject domain = Domain(roots);
                domain.Parent!.AsArray().Remove(domain);
                ClaimSetsOf(domain).Add(Assignment(Reader, "Read"));
                roots.Add(
                    placement == "root"
                        ? domain
                        : new JsonObject
                        {
                            ["name"] = "http://example.org/identity/claims/custom/container",
                            ["claims"] = new JsonArray(domain),
                        }
                );
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            var policyBefore = await catalog.EffectiveAsync(Reader);
            foreach (string name in Leaves("5.2").Where(n => !n.Contains("/tpdm/")))
            {
                policyBefore[name].Should().Be("Read=NamespaceBased");
            }
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.AuditAsync()).Should().Be(auditBefore);
            (await catalog.EffectiveAsync(Reader)).Should().Equal(policyBefore);
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    // Two survey domains no longer stop a DS 5.2 or unidentified catalog: only a DS 6.1-identified
    // catalog must hold exactly one, and its duplicate-domain conflicts are covered elsewhere.
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_a_non_ds61_catalog_with_duplicate_survey_domains(bool omitTpdmClaims)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("5.2", oldCatalog: false);
            await catalog.MutateAsync(roots =>
            {
                if (omitTpdmClaims)
                {
                    foreach (string name in Leaves("5.2").Where(n => n.Contains("/tpdm/")))
                    {
                        JsonObject resource = Claim(roots, name);
                        resource.Parent!.AsArray().Remove(resource);
                    }
                }
                roots.Add(Domain(roots).DeepClone());
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            var policyBefore = await catalog.EffectiveAsync(Reader);
            var auditBefore = await catalog.AuditAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.AuditAsync()).Should().Be(auditBefore);
            (await catalog.EffectiveAsync(Reader)).Should().Equal(policyBefore);
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_leaves_ds52_without_a_Reader_catalog_identity_unchanged()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("5.2", oldCatalog: false);
            await catalog.ExecuteAsync(
                """DELETE FROM dmscs.ClaimSet WHERE ClaimSetName = @Reader;""",
                new { Reader }
            );
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            catalog.DeployOk();
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task It_keeps_inherited_ds52_policy_unchanged(
        bool readOnlyCustomization,
        bool omitTpdmClaims
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("5.2", oldCatalog: false);
            if (readOnlyCustomization || omitTpdmClaims)
            {
                await catalog.MutateAsync(hierarchy =>
                {
                    if (readOnlyCustomization)
                    {
                        JsonNode reader = ReaderOf(Claim(hierarchy, RelationshipBasedData))!;
                        reader["actions"] = new JsonArray(new JsonObject { ["name"] = "Read" });
                    }

                    if (omitTpdmClaims)
                    {
                        // The tpdm survey claims are optional; a catalog may omit both.
                        foreach (string name in Leaves("5.2").Where(l => l.Contains("/tpdm/")))
                        {
                            JsonObject resource = Claim(hierarchy, name);
                            resource.Parent!.AsArray().Remove(resource);
                        }
                    }
                });
            }
            JsonArray roots = await catalog.RootsAsync();
            ReaderOf(Domain(roots)).Should().BeNull("DS 5.2 Reader is inherited");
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
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in Leaves("5.2").Where(l => !omitTpdmClaims || !l.Contains("/tpdm/")))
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
public class Given_PublisherReaderSurvey_reparented_resources
{
    public static IEnumerable<TestCaseData> Cases() =>
        Leaves("6.1")
            .SelectMany(leaf =>
                new[] { true, false }.Select(oldCatalog => new TestCaseData(leaf, oldCatalog))
            );

    [TestCaseSource(nameof(Cases))]
    public async Task It_rejects_a_missing_reparented_grant_without_mutation(string leaf, bool oldCatalog)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog);
            await catalog.MutateAsync(roots => ReparentSurveyResource(roots, leaf));
            (await catalog.EffectiveAsync(Reader)).Should().NotContainKey(leaf);
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            string error = ErrorText(catalog.Deploy());

            error.Should().Contain(SurveyCatalog.ScriptIdentity).And.Contain("reader-leaf-not-granted");
            (await catalog.SnapshotAsync())
                .Should()
                .BeEquivalentTo(before, "failed upgrades leave data, audits and journal unchanged");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCaseSource(nameof(Cases))]
    public async Task It_preserves_a_compatible_reparented_policy(string leaf, bool oldCatalog)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog);
            await catalog.MutateAsync(roots =>
                ClaimSetsOf(ReparentSurveyResource(roots, leaf))
                    .Add(Assignment(Reader, "Read", "ReadChanges"))
            );
            JsonArray before = await catalog.RootsAsync();
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();
            SortedDictionary<string, string> namedBefore = await catalog.NamedPolicyAsync("6.1");

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            JsonNode.DeepEquals(WithoutReader(after), WithoutReader(before)).Should().BeTrue();
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(namedBefore);
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string resource in Leaves("6.1"))
            {
                reader[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", resource);
            }
            SurveyCatalog.State stateAfter = await catalog.SnapshotAsync();
            stateAfter.ClaimSets.Should().Equal(stateBefore.ClaimSets);
            stateAfter.ResourceClaims.Should().Equal(stateBefore.ResourceClaims);
            stateAfter.Journal.Should().Equal(stateBefore.Journal.Append(SurveyCatalog.ScriptName));
            if (!oldCatalog)
            {
                stateAfter
                    .Hierarchy.Should()
                    .Equal(stateBefore.Hierarchy, "already-correct policies retain all audits");
            }
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(stateAfter);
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
                JsonObject defaults = DefaultFor("Read ", "NoFurtherAuthorizationRequired");
                if (hasExactLeafDefault)
                {
                    defaults["actions"]!
                        .AsArray()
                        .Add(DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone());
                }

                Claim(roots, Leaves("6.1")[0])["defaultAuthorization"] = defaults;
            });
            JsonArray before = await catalog.RootsAsync();

            catalog.DeployOk();

            JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), before).Should().BeTrue();
            (await catalog.EffectiveAsync(Reader))
                .Where(kv => Leaves("6.1").Contains(kv.Key))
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
                        ["defaultAuthorization"] = DefaultFor("Read", "NamespaceBased"),
                        ["claimSets"] = new JsonArray(Assignment(CustomSet, "Read")),
                    }
                );
                ClaimSetsOf(Claim(roots, "http://ed-fi.org/identity/claims/ed-fi/survey"))
                    .Add(Assignment(CustomSet, "Read"));
                ClaimSetsOf(Claim(roots, "http://ed-fi.org/identity/claims/ed-fi/student"))
                    .Add(Assignment(CustomSet, "Read", "Update"));
            });
            JsonArray before = await catalog.RootsAsync();
            SortedDictionary<string, string> customBefore = await catalog.EffectiveAsync(CustomSet);
            SortedDictionary<string, string> namedBefore = await catalog.NamedPolicyAsync("6.1");
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            JsonNode.DeepEquals(WithoutReader(after), before).Should().BeTrue();
            (await catalog.EffectiveAsync(CustomSet)).Should().Equal(customBefore);
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(namedBefore);
            (await catalog.SnapshotAsync()).ClaimSets.Should().Equal(stateBefore.ClaimSets);
            (await catalog.EffectiveAsync(Reader))["http://ed-fi.org/identity/claims/ed-fi/survey"]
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
    [TestCase(false, Reader)]
    [TestCase(true, Reader + " ")]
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
                    ["name"] = hasSurveyDomain ? SurveyDomain : CustomResource,
                    ["defaultAuthorization"] = DefaultFor("Read", "NoFurtherAuthorizationRequired"),
                    ["claimSets"] = new JsonArray(Assignment(CustomSet, "Read")),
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

[TestFixture]
public class Given_PublisherReaderSurvey_a_populated_catalog_without_a_survey_policy
{
    [TestCase("missing")]
    [TestCase("empty")]
    public async Task It_leaves_the_catalog_unchanged_and_journals_once(string hierarchyState)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.ExecuteAsync(
                hierarchyState == "missing"
                    ? """DELETE FROM dmscs.ClaimsHierarchy;"""
                    : """UPDATE dmscs.ClaimsHierarchy SET Hierarchy = N'[]';"""
            );
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));

            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_compatible_custom_catalog
{
    [TestCase("survey", "", "", true)]
    [TestCase("SURVEY", "", "", true)]
    [TestCase("sur\u200Bvey", "", "", true)]
    [TestCase("SURVEY", "Read", "", true)]
    [TestCase("SURVEY", "Create", "NamespaceBased", false)]
    [TestCase("SURVEY", "Read", "NoFurtherAuthorizationRequired", false)]
    public async Task It_validates_the_completed_policy_across_equivalent_survey_claims(
        string suffix,
        string action,
        string strategy,
        bool compatible
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots => AddSurveyResourceAlias(roots, suffix, action, strategy));
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            if (!compatible)
            {
                ErrorText(catalog.Deploy()).Should().Contain("reader-effective-policy");
                (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
                return;
            }

            catalog.DeployOk();

            JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), rootsBefore).Should().BeTrue();
            var policy = await catalog.EffectiveAsync(Reader);
            foreach (string resource in Leaves("6.1"))
            {
                policy[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
            }
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            await catalog.RunScriptDirectlyAsync();
            catalog.DeployOk();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase(true, "Read,ReadChanges", "NamespaceBased", true)]
    [TestCase(true, "Read", "NamespaceBased", false)]
    [TestCase(true, "Read,ReadChanges", "NoFurtherAuthorizationRequired", false)]
    [TestCase(true, "Read,ReadChanges", "", false)]
    [TestCase(false, "Read,ReadChanges", "NamespaceBased", false)]
    public async Task It_compares_combined_extension_access_before_completing_the_domain(
        bool equivalentResource,
        string actions,
        string strategy,
        bool grantsDomain
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
                AddEquivalentExtensionGrant(roots, equivalentResource, actions, strategy)
            );
            JsonArray rootsBefore = await catalog.RootsAsync();
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);

            catalog.DeployOk();

            if (grantsDomain)
            {
                JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), rootsBefore).Should().BeTrue();
                (await catalog.EffectiveAsync(Reader))[CustomDomainLeaf]
                    .Should()
                    .Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
            }
            else
            {
                // The domain grant would change the extension, so the survey leaves are granted directly.
                AssertSurveyLeafGrants(
                    rootsBefore,
                    await catalog.RootsAsync(),
                    readerBefore,
                    await catalog.EffectiveAsync(Reader)
                );
            }
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            await catalog.RunScriptDirectlyAsync();
            catalog.DeployOk();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_keeps_an_intentionally_omitted_survey_resource_omitted()
    {
        SurveyCatalog catalog = new();
        try
        {
            string omitted = Leaves("6.1")[0];
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject resource = Claim(roots, omitted);
                resource.Parent!.AsArray().Remove(resource);
            });
            JsonArray before = await catalog.RootsAsync();
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            JsonNode.DeepEquals(WithoutReader(after), before).Should().BeTrue();
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            reader.Should().NotContainKey(omitted);
            foreach (string resource in Leaves("6.1").Where(l => l != omitted))
            {
                reader[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", resource);
            }
            (await catalog.SnapshotAsync())
                .Journal.Should()
                .Equal(stateBefore.Journal.Append(SurveyCatalog.ScriptName));
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_keeps_a_domain_under_a_custom_parent_that_retains_the_Reader_policy()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: false);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                roots.Remove(domain);
                roots.Add(
                    new JsonObject
                    {
                        ["name"] = "http://example.org/identity/claims/custom/container",
                        ["claims"] = new JsonArray(domain),
                    }
                );
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string resource in Leaves("6.1"))
            {
                reader[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", resource);
            }

            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_validates_a_ds61_domain_nested_under_relationshipBasedData_that_keeps_its_grant()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: false);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                roots.Remove(domain);
                Claim(roots, RelationshipBasedData)["claims"]!.AsArray().Add(domain);
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "token and audits included");
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string resource in Leaves("6.1"))
            {
                reader[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", resource);
            }
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase(CustomDomainLeaf)]
    [TestCase("http://ed-fi.org/identity/claims/tpdm/surveyResponsePersonTargetAssociation")]
    public async Task It_keeps_the_Reader_policy_of_a_custom_domain_leaf_that_has_its_own_grant(
        string leafName
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject leaf = AddCustomDomainLeaf(roots);
                leaf["name"] = leafName;
                ClaimSetsOf(leaf).Add(Assignment(Reader, "Read", "ReadChanges"));
            });
            JsonArray before = await catalog.RootsAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);
            readerBefore[leafName].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased");

            catalog.DeployOk();

            JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), before).Should().BeTrue();
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            reader[leafName].Should().Be(readerBefore[leafName]);
            foreach (string resource in Leaves("6.1"))
            {
                reader[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased", resource);
            }
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_does_not_treat_a_distinct_unicode_custom_claim_as_a_survey_resource()
    {
        SurveyCatalog catalog = new();
        try
        {
            const string Custom = "http://ed-fi.org/identity/claims/ed-fi/survey\u00E9";
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots => roots.Add(new JsonObject { ["name"] = Custom }));
            JsonArray before = await catalog.RootsAsync();
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();

            catalog.DeployOk();

            JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), before).Should().BeTrue();
            (await catalog.EffectiveAsync(Reader)).Should().NotContainKey(Custom);
            (await catalog.SnapshotAsync())
                .Journal.Should()
                .Equal(stateBefore.Journal.Append(SurveyCatalog.ScriptName));
        }
        finally
        {
            await catalog.Database.DropAsync();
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

    private static SurveyConflictCase[] AllCases() =>
        [
            .. CommonConflicts().Select(c => Case(c.Name, c.Mutate, c.Reason)),
            Case(
                "root_padded_read",
                roots => ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "Read ", "ReadChanges")),
                "reader-action-unsupported"
            ),
            Case(
                "root_padded_read_changes",
                roots => ClaimSetsOf(Domain(roots)).Add(Assignment(Reader, "Read", "ReadChanges ")),
                "reader-action-unsupported"
            ),
            Case(
                "descendant_padded_action",
                roots => ClaimSetsOf(Claim(roots, Leaf("survey"))).Add(Assignment(Reader, "Read ")),
                "reader-effective-policy"
            ),
            Case(
                "descendant_distinct_padded_action",
                roots => ClaimSetsOf(Claim(roots, Leaf("survey"))).Add(Assignment(Reader, "Read", "Read ")),
                "reader-effective-policy"
            ),
            Case(
                "domain_padded_default_read",
                roots =>
                    Domain(roots)["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Single(a => NameOf(a) == "Read")!["name"] = "Read ",
                "domain-default-incompatible"
            ),
            Case(
                "domain_padded_default_read_changes",
                roots =>
                    Domain(roots)["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Single(a => NameOf(a) == "ReadChanges")!["name"] = "ReadChanges ",
                "domain-default-incompatible"
            ),
            Case(
                "domain_padded_default_strategy",
                roots =>
                    Domain(roots)["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Single(a => NameOf(a) == "Read")!["authorizationStrategies"]![0]!["name"] =
                        "NamespaceBased ",
                "domain-default-incompatible"
            ),
            Case(
                "descendant_padded_default_strategy",
                roots =>
                    Claim(roots, Leaf("survey"))["defaultAuthorization"] = DefaultFor(
                        "Read",
                        "NamespaceBased "
                    ),
                "reader-effective-policy"
            ),
            Case(
                "descendant_padded_override_strategy",
                roots =>
                {
                    JsonObject assignment = Assignment(Reader, "Read");
                    assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                        new JsonObject { ["name"] = "NamespaceBased " }
                    );
                    ClaimSetsOf(Claim(roots, Leaf("survey"))).Add(assignment);
                },
                "reader-effective-policy"
            ),
            Case(
                "padded_actions_key_cannot_hide_a_write",
                roots =>
                {
                    JsonObject assignment = Assignment(Reader, "Read", "Create");
                    assignment["actions "] = new JsonArray(new JsonObject { ["name"] = "ReadChanges" });
                    ClaimSetsOf(Domain(roots)).Add(assignment);
                },
                "reader-action-unsupported"
            ),
            Case(
                "padded_override_key_does_not_supply_a_strategy",
                roots =>
                {
                    JsonObject assignment = Assignment(Reader, "Read");
                    assignment["actions"]![0]!["authorizationStrategyOverrides "] = new JsonArray(
                        new JsonObject { ["name"] = "NamespaceBased" }
                    );
                    JsonObject leaf = Claim(roots, Leaf("survey"));
                    leaf["defaultAuthorization"] = DefaultFor("Read", "NoFurtherAuthorizationRequired");
                    ClaimSetsOf(leaf).Add(assignment);
                },
                "reader-effective-policy"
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
            // Inconsistent or malformed stored catalogs.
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

            string error = ErrorText(catalog.Deploy());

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
                JsonArray sets = ClaimSetsOf(Domain(roots));
                foreach (string lookalike in lookalikes)
                {
                    sets.Add(Assignment(lookalike, "Create"));
                }
            });
            JsonArray before = await catalog.RootsAsync();

            catalog.DeployOk();

            JsonArray sets = ClaimSetsOf(Domain(await catalog.RootsAsync()));
            foreach (string lookalike in lookalikes)
            {
                JsonNode kept = sets.Single(c => NameOf(c) == lookalike)!;
                kept["actions"]!.AsArray().Should().ContainSingle().Which!["name"]!
                    .GetValue<string>()
                    .Should()
                    .Be("Create");
            }

            sets.Single(c => NameOf(c) == Reader)!["actions"]!
                .AsArray()
                .Select(a => a!["name"]!.GetValue<string>())
                .Should()
                .Equal("Read", "ReadChanges");
            sets.Count.Should().Be(ClaimSetsOf(Domain(before)).Count + 1);
            (await catalog.EffectiveAsync(Reader))
                .Where(kv => Leaves("6.1").Contains(kv.Key))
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

            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in Leaves(standard))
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
            (await catalog.EffectiveAsync(Reader))["http://ed-fi.org/identity/claims/ed-fi/survey"]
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
                ClaimSetsOf(Domain(committed)).Add(Assignment(Reader, "Create"));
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
            AllClaims(after).Should().Contain(c => NameOf(c) == UnrelatedClaim);
            if (conflicting)
            {
                ErrorText(result).Should().Contain("reader-action-unsupported");
                ErrorText(result).Should().NotContain("Create", "stored action names stay out of the log");
                JsonNode
                    .DeepEquals(after, committed)
                    .Should()
                    .BeTrue("a rolled-back migration leaves no partial data");
                (await catalog.Database.JournalAsync()).Should().NotContain(SurveyCatalog.ScriptName);
            }
            else
            {
                result.Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();
                ReaderOf(Domain(after))!["actions"]!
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

    [Test]
    public async Task It_does_not_deadlock_with_a_writer_that_changes_the_catalog_then_the_hierarchy()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            JsonArray committed = await catalog.RootsAsync();
            committed.Add(new JsonObject { ["name"] = "http://example.org/identity/claims/custom/ordered" });

            // The CMS claims write order: ClaimSet first, then ClaimsHierarchy.
            await using SqlConnection writer = await catalog.OpenAsync();
            await using DbTransaction transaction = await writer.BeginTransactionAsync();
            await writer.ExecuteAsync(
                """INSERT INTO dmscs.ClaimSet (ClaimSetName, IsSystemReserved) VALUES (N'Ordered', 0);""",
                transaction: transaction
            );

            Task<DatabaseDeployResult> deployment = Task.Run(catalog.Deploy);
            await WaitUntilBlockedAsync(catalog, deployment);
            await writer.ExecuteAsync(
                """UPDATE dmscs.ClaimsHierarchy SET Hierarchy = @Hierarchy;""",
                new { Hierarchy = committed.ToJsonString() },
                transaction
            );
            await transaction.CommitAsync();

            (await deployment).Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();
            AllClaims(await catalog.RootsAsync())
                .Should()
                .Contain(c => NameOf(c) == "http://example.org/identity/claims/custom/ordered");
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

            ErrorText(catalog.Deploy()).Should().Contain("injected failure");
            SurveyCatalog.State failed = await catalog.SnapshotAsync();
            failed.Hierarchy.Should().Equal(before.Hierarchy);
            failed.Journal.Should().NotContain(SurveyCatalog.ScriptName);

            await catalog.ExecuteAsync("""DROP TRIGGER dmscs.TR_dms1677_inject_failure;""");

            catalog.DeployOk();
            SurveyCatalog.State retried = await catalog.SnapshotAsync();
            retried.Journal.Count(s => s == SurveyCatalog.ScriptName).Should().Be(1);
            ClaimSetsOf(Domain(await catalog.RootsAsync())).Count(c => NameOf(c) == Reader).Should().Be(1);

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
            (await catalog.EffectiveAsync(Reader)).Should().ContainKey(Leaves("6.1")[0]);
            SortedDictionary<string, string> named = await catalog.NamedPolicyAsync("6.1");
            SortedDictionary<string, string> readerAfterUpgrade = await catalog.EffectiveAsync(Reader);

            var loader = catalog.Loader("6.1");
            ClaimsDocument corrected = catalog.Provider("6.1").GetClaimsDocumentNodes();
            JsonArray oldHierarchy = WithoutReader(
                JsonNode.Parse(corrected.ClaimsHierarchyNode.ToJsonString())!.AsArray()
            );
            ClaimsDocument oldSource = new(
                JsonNode.Parse(corrected.ClaimSetsNode.ToJsonString())!,
                oldHierarchy
            );

            // A wholesale replacement from an old source undoes the one-time correction.
            (await loader.UpdateClaimsAsync(oldSource)).Should().BeOfType<ClaimsDataLoadResult.Success>();
            (await catalog.EffectiveAsync(Reader)).Keys.Should().NotIntersectWith(Leaves("6.1"));
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(named);

            // The corrected source restores the exact Reader policy with no forced normalization.
            (await loader.UpdateClaimsAsync(corrected)).Should().BeOfType<ClaimsDataLoadResult.Success>();
            (await catalog.EffectiveAsync(Reader)).Should().Equal(readerAfterUpgrade);
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(named);
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in Leaves("6.1"))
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
public class Given_PublisherReaderSurvey_effectively_correct_leaf_policies
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_effective_namespace_access_with_case_variant_actions(
        bool explicitOverrides
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: false);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                foreach (JsonObject action in ReaderOf(domain)!["actions"]!.AsArray().OfType<JsonObject>())
                {
                    string name = action["name"]!.GetValue<string>().ToLowerInvariant();
                    action["name"] = name;
                    if (explicitOverrides)
                    {
                        action["authorizationStrategyOverrides"] = new JsonArray(
                            new JsonObject { ["name"] = "NamespaceBased" }
                        );
                    }
                    else
                    {
                        domain["defaultAuthorization"]!["actions"]!
                            .AsArray()
                            .Add(DefaultFor(name, "NamespaceBased")["actions"]![0]!.DeepClone());
                    }
                }
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> policyBefore = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in Leaves("6.1"))
            {
                policyBefore[leaf].Should().Be("read=NamespaceBased;readchanges=NamespaceBased");
            }

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "including token and audit fields");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.EffectiveAsync(Reader)).Should().Equal(policyBefore);
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task It_preserves_correct_leaf_policies_without_requiring_a_root_edit(
        bool leafGrants,
        bool namespaceOverride
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: leafGrants);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                if (leafGrants)
                {
                    foreach (string name in Leaves("6.1"))
                    {
                        ClaimSetsOf(Claim(roots, name)).Add(Assignment(Reader, "Read", "ReadChanges"));
                    }
                    AddCustomDomainLeaf(roots);
                }
                else
                {
                    foreach (string name in Leaves("6.1"))
                    {
                        Claim(roots, name)["defaultAuthorization"] = domain[
                            "defaultAuthorization"
                        ]!.DeepClone();
                    }
                    domain["defaultAuthorization"] = DefaultFor("Read", "NoFurtherAuthorizationRequired");
                    if (namespaceOverride)
                    {
                        ReaderOf(domain)!["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                            new JsonObject { ["name"] = "NamespaceBased" }
                        );
                    }
                }
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);
            foreach (string name in Leaves("6.1"))
            {
                readerBefore[name].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
            }

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.Hierarchy.Should().Equal(before.Hierarchy, "including token and audit fields");
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            (await catalog.EffectiveAsync(Reader)).Should().Equal(readerBefore);
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase("sur\tvey", false)]
    [TestCase("sur\nvey", false)]
    [TestCase("sur\tvey", true)]
    [TestCase("sur\nvey", true)]
    [TestCase("\u017Furvey", false)]
    [TestCase("\u017Furvey", true)]
    public async Task It_preserves_distinct_custom_names(string suffix, bool underDomain)
    {
        string custom = $"http://ed-fi.org/identity/claims/ed-fi/{suffix}";
        StringComparer.InvariantCultureIgnoreCase.Equals(custom, Leaves("6.1")[0]).Should().BeFalse();
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonArray parent = underDomain ? Domain(roots)["claims"]!.AsArray() : roots;
                parent.Add(new JsonObject { ["name"] = custom });
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            JsonArray rootsBefore = await catalog.RootsAsync();
            SortedDictionary<string, string> readerBefore = await catalog.EffectiveAsync(Reader);

            catalog.DeployOk();

            SortedDictionary<string, string> readerAfter = await catalog.EffectiveAsync(Reader);
            readerAfter.Should().NotContainKey(custom);
            if (underDomain)
            {
                // The domain grant would reach the custom leaf, so the survey leaves are granted directly.
                AssertSurveyLeafGrants(rootsBefore, await catalog.RootsAsync(), readerBefore, readerAfter);
            }
            else
            {
                JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), rootsBefore).Should().BeTrue();
            }
            (await catalog.SnapshotAsync())
                .Journal.Should()
                .Equal(before.Journal.Append(SurveyCatalog.ScriptName));
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_an_unrelated_long_claim_name
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task It_preserves_long_names_when_upgrading_or_already_correct(bool alreadyCorrect)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: !alreadyCorrect);
            string name = "http://example.org/" + new string('x', 5000);
            await catalog.MutateAsync(roots => roots.Add(new JsonObject { ["name"] = name }));
            JsonArray before = await catalog.RootsAsync();
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            Claim(after, name).Should().NotBeNull();
            JsonNode.DeepEquals(WithoutReader(after), WithoutReader(before)).Should().BeTrue();
            if (alreadyCorrect)
            {
                (await catalog.SnapshotAsync()).Hierarchy.Should().Equal(stateBefore.Hierarchy);
            }
            (await catalog.SnapshotAsync())
                .Journal.Should()
                .Equal(stateBefore.Journal.Append(SurveyCatalog.ScriptName));
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_a_scalar_strategy
{
    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(true, false)]
    public async Task It_reports_the_location_and_preserves_all_data(bool isOverride, bool first)
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            JsonArray roots = await catalog.RootsAsync();
            JsonObject domain = Domain(roots);
            string location = $"$[{roots.IndexOf(domain)}]";
            JsonArray strategies;
            if (isOverride)
            {
                JsonObject reader = Assignment(Reader, "Read");
                strategies = new JsonArray(new JsonObject { ["name"] = "NamespaceBased" });
                reader["actions"]![0]!["authorizationStrategyOverrides"] = strategies;
                ClaimSetsOf(domain).Add(reader);
            }
            else
            {
                strategies = domain["defaultAuthorization"]!["actions"]![0]![
                    "authorizationStrategies"
                ]!.AsArray();
            }
            strategies.Insert(first ? 0 : strategies.Count, JsonValue.Create("not an object"));
            await catalog.WriteHierarchyAsync(roots);
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            string error = ErrorText(catalog.Deploy());

            error.Should().Contain("malformed-policy").And.Contain($"location {location},");
            (await catalog.SnapshotAsync())
                .Should()
                .BeEquivalentTo(before, "failure preserves policy, audits and journal");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_an_unused_long_policy_name
{
    [TestCase("default", false)]
    [TestCase("default", true)]
    [TestCase("other-action", false)]
    [TestCase("other-action", true)]
    [TestCase("unused-grant", false)]
    [TestCase("unused-grant", true)]
    public async Task It_preserves_long_policy_names_without_changing_the_Reader_contract(
        string nameLocation,
        bool alreadyCorrect
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: !alreadyCorrect);
            string name = new('x', 5000);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                if (nameLocation == "other-action")
                {
                    JsonNode seedLoader = ClaimSetsOf(domain).Single(c => NameOf(c) == "SeedLoader")!;
                    seedLoader["actions"]!.AsArray().Add(new JsonObject { ["name"] = name });
                }
                else if (nameLocation == "unused-grant")
                {
                    ClaimSetsOf(domain).Add(Assignment(name, "Read"));
                }
                else
                {
                    domain["defaultAuthorization"]!["actions"]!
                        .AsArray()
                        .Add(DefaultFor(name, "NamespaceBased")["actions"]![0]!.DeepClone());
                }
            });
            JsonArray before = await catalog.RootsAsync();
            SurveyCatalog.State stateBefore = await catalog.SnapshotAsync();
            SortedDictionary<string, string> namedBefore = await catalog.NamedPolicyAsync("6.1");

            catalog.DeployOk();

            JsonNode
                .DeepEquals(WithoutReader(await catalog.RootsAsync()), WithoutReader(before))
                .Should()
                .BeTrue();
            (await catalog.NamedPolicyAsync("6.1")).Should().Equal(namedBefore);
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string resource in Leaves("6.1"))
            {
                reader[resource].Should().Be("Read=NamespaceBased;ReadChanges=NamespaceBased");
            }
            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(stateBefore.ClaimSets);
            after.ResourceClaims.Should().Equal(stateBefore.ResourceClaims);
            after.Journal.Should().Equal(stateBefore.Journal.Append(SurveyCatalog.ScriptName));
            if (alreadyCorrect)
            {
                after.Hierarchy.Should().Equal(stateBefore.Hierarchy, "including token and audit values");
            }
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after, "replay is a complete no-op");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }
}

[TestFixture]
public class Given_PublisherReaderSurvey_combined_action_strategies
{
    [TestCase(false, "read", "", true)]
    [TestCase(true, "read", "", true)]
    [TestCase(false, "readChanges", "", true)]
    [TestCase(true, "readChanges", "", true)]
    [TestCase(false, "read", "NamespaceBased", true)]
    [TestCase(true, "read", "NamespaceBased", true)]
    [TestCase(false, "read", "NamespaceBased+NamespaceBased", true)]
    [TestCase(true, "read", "NamespaceBased+NamespaceBased", true)]
    [TestCase(false, "read", "NamespaceBased+NoFurtherAuthorizationRequired", false)]
    [TestCase(true, "read", "NamespaceBased+NoFurtherAuthorizationRequired", false)]
    [TestCase(false, "read", "NoFurtherAuthorizationRequired", false)]
    [TestCase(true, "read", "NoFurtherAuthorizationRequired", false)]
    [TestCase(false, "readChanges", "NamespaceBased ", false)]
    [TestCase(true, "readChanges", "NamespaceBased ", false)]
    public async Task It_validates_the_combined_policy_after_resolving_each_spelling(
        bool alreadyCorrect,
        string alias,
        string strategy,
        bool compatible
    )
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: !alreadyCorrect);
            await catalog.MutateAsync(roots =>
            {
                JsonObject assignment = Assignment(Reader, alias);
                if (strategy.Length > 0)
                {
                    assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                        strategy.Split('+').Select(s => (JsonNode)new JsonObject { ["name"] = s }).ToArray()
                    );
                }
                // No exact default exists for this alias. Canonical inherited actions still
                // contribute NamespaceBased, unless the alias adds an incompatible strategy.
                ClaimSetsOf(Claim(roots, Leaves("6.1")[0])).Add(assignment);
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();
            JsonArray rootsBefore = await catalog.RootsAsync();
            var auditBefore = await catalog.AuditAsync();

            if (!compatible)
            {
                ErrorText(catalog.Deploy()).Should().Contain("reader-effective-policy");
                (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
                return;
            }

            catalog.DeployOk();

            SurveyCatalog.State after = await catalog.SnapshotAsync();
            after.ClaimSets.Should().Equal(before.ClaimSets);
            after.ResourceClaims.Should().Equal(before.ResourceClaims);
            after.Journal.Should().Equal(before.Journal.Append(SurveyCatalog.ScriptName));
            if (alreadyCorrect)
            {
                after.Hierarchy.Should().Equal(before.Hierarchy, "including token and audit values");
            }
            else
            {
                JsonNode.DeepEquals(WithoutReader(await catalog.RootsAsync()), rootsBefore).Should().BeTrue();
                (await catalog.AuditAsync()).Token.Should().BeAfter(auditBefore.Token);
            }
            string expectedAlias = $"{alias}={strategy}";
            (await catalog.EffectiveAsync(Reader))[Leaves("6.1")[0]]
                .Should()
                .Be($"Read=NamespaceBased;ReadChanges=NamespaceBased;{expectedAlias}");
            await catalog.RunScriptDirectlyAsync();
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(after, "replay is a complete no-op");
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_reports_canonical_actions_in_conflict_diagnostics(bool onLeaf)
    {
        const string alias = "re\u00adad";
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject assignment = Assignment(Reader, alias);
                assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                    new JsonObject { ["name"] = "NoFurtherAuthorizationRequired" }
                );
                ClaimSetsOf(onLeaf ? Claim(roots, Leaves("6.1")[0]) : Domain(roots)).Add(assignment);
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            string error = ErrorText(catalog.Deploy());

            error
                .Should()
                .Contain(onLeaf ? "reader-effective-policy" : "reader-override")
                .And.Contain("location ")
                .And.Contain("action Read)")
                .And.NotContain(alias);
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_still_requires_the_default_for_the_missing_action()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonObject domain = Domain(roots);
                ClaimSetsOf(domain).Add(Assignment(Reader, "read"));
                domain["defaultAuthorization"] = DefaultFor("read", "NamespaceBased");
            });
            SurveyCatalog.State before = await catalog.SnapshotAsync();

            string error = ErrorText(catalog.Deploy());

            error.Should().Contain("domain-default-incompatible").And.Contain("action ReadChanges)");
            (await catalog.SnapshotAsync()).Should().BeEquivalentTo(before);
        }
        finally
        {
            await catalog.Database.DropAsync();
        }
    }

    [Test]
    public async Task It_uses_the_first_of_repeated_namespace_defaults_as_the_resolver_does()
    {
        SurveyCatalog catalog = new();
        try
        {
            await catalog.PrepareAsync("6.1", oldCatalog: true);
            await catalog.MutateAsync(roots =>
            {
                JsonArray defaults = Domain(roots)["defaultAuthorization"]!["actions"]!.AsArray();
                foreach (string action in new[] { "Read", "ReadChanges" })
                {
                    defaults.Add(defaults.Single(a => NameOf(a) == action)!.DeepClone());
                }
            });
            JsonArray before = await catalog.RootsAsync();

            catalog.DeployOk();

            JsonArray after = await catalog.RootsAsync();
            ReaderOf(Domain(after))!["actions"]!
                .AsArray()
                .Select(NameOf)
                .Should()
                .Equal("Read", "ReadChanges");
            JsonNode.DeepEquals(WithoutReader(after), before).Should().BeTrue();
            SortedDictionary<string, string> reader = await catalog.EffectiveAsync(Reader);
            foreach (string leaf in Leaves("6.1"))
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
