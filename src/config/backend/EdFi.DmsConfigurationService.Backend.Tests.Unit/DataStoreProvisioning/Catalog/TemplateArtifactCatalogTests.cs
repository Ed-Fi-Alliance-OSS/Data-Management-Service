// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning.Catalog;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning.Manifest;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning.Packaging;
using EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Manifest;
using EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Packaging;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using LogEntry = EdFi.DmsConfigurationService.Backend.Tests.Unit.Jobs.LogEntry;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit.DataStoreProvisioning.Catalog;

/// <summary>
/// Spec 6.2 through the catalog over builder packages: file names derive from the allowlist alone; a missing
/// package is <c>ArtifactMissing</c> before anything is staged; every malformed and mismatching package is one
/// failure code with the fixed operation that names the failed check; each configuration comparison of
/// step 6, including every <c>Compatibility:*</c> expectation and the Minimal-under-Sample case, is refused
/// in the delivered order; the readiness probe reports a catalog that agrees with itself but not with the deployment; and the pin changes with the artifact bytes
/// under an otherwise identical manifest, which the orchestrator refuses before any engine call. Every
/// resolution releases its private directory.
/// </summary>
public class TemplateArtifactCatalogTests
{
    private static readonly string _otherHash = string.Concat(Enumerable.Repeat("ef", 32));

    private static DmsProvisioningFailure FailureOf(DmsArtifactResolution resolution) =>
        resolution.Should().BeOfType<DmsArtifactResolution.Failure>().Subject.Detail;

    private static DmsTrustedArtifactPin PinOf(DmsArtifactResolution resolution) =>
        resolution.Should().BeOfType<DmsArtifactResolution.Resolved>().Subject.Pin;

    /// <summary>One resolution in its own workspace, with what the operations root held afterwards.</summary>
    private sealed record Outcome(
        DmsArtifactResolution Resolution,
        string[] OperationEntries,
        LogEntry[] Logs
    );

    private static async Task<Outcome> ResolveInOwnWorkspace(
        Action<CatalogWorkspace> arrange,
        Func<CatalogWorkspace, DmsDataStoreProvisioningOptions>? options = null,
        DmsDatabaseTemplate? template = null
    )
    {
        using CatalogWorkspace workspace = new();
        arrange(workspace);
        TemplateArtifactCatalog catalog = workspace.Catalog(options?.Invoke(workspace));
        DmsArtifactResolution resolution = await catalog.ResolveAsync(
            template ?? DmsDatabaseTemplate.Minimal,
            CancellationToken.None
        );
        return new Outcome(resolution, workspace.OperationEntries, [.. workspace.Logger.Entries]);
    }

    /// <summary>An operations root that does not exist: staging there fails as <c>StagingFailed</c>, so a verdict reached before staging proves staging never ran.</summary>
    private static DmsDataStoreProvisioningOptions WithoutOperationsRoot(CatalogWorkspace workspace)
    {
        DmsDataStoreProvisioningOptions options = workspace.Options();
        options.OperationDirectory = Path.Combine(workspace.OperationsRoot, "missing");
        return options;
    }

    [TestFixture]
    public class Given_a_valid_catalog
    {
        private CatalogWorkspace _workspace = null!;
        private TestTemplatePackage _minimal = null!;
        private TestTemplatePackage _sample = null!;
        private DmsArtifactResolution _minimalResolution = null!;
        private DmsArtifactResolution _sampleResolution = null!;
        private IReadOnlyList<DmsReadinessReason> _reasons = [];
        private string[] _operationEntries = [];

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            (_minimal, _sample) = _workspace.BuildBoth();
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            _minimalResolution = await catalog.ResolveAsync(
                DmsDatabaseTemplate.Minimal,
                CancellationToken.None
            );
            _sampleResolution = await catalog.ResolveAsync(
                DmsDatabaseTemplate.Sample,
                CancellationToken.None
            );
            _reasons = (await catalog.ValidateAsync(CancellationToken.None)).Reasons;
            _operationEntries = _workspace.OperationEntries;
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        private static DmsTrustedArtifactPin ExpectedPin(
            TestTemplatePackage package,
            string templateKind = RestoreManifest.MinimalTemplateKind
        ) =>
            new()
            {
                ContractVersion = DmsTrustedArtifactPin.CurrentContractVersion,
                Provider = DmsDataStoreProvisioningOptions.PostgresqlProvider,
                PackageId = package.PackageId,
                PackageVersion = package.PackageVersion,
                PackageSha256 = package.PackageSha256,
                ArtifactSha256 = package.ArtifactSha256,
                TemplateKind = templateKind,
                DataStandardVersion = "5.2.0",
                EffectiveSchemaHash = RestoreManifestSample.EffectiveSchemaHash,
                InventorySha256 = RestoreManifestSample.InventorySha256,
                ApiSchemaFormatVersion = "1.0.0",
                RelationalMappingVersion = "v2",
            };

        [Test]
        public void It_pins_the_minimal_package_from_the_allowlist_and_its_manifest() =>
            PinOf(_minimalResolution).Should().Be(ExpectedPin(_minimal));

        [Test]
        public void It_pins_the_sample_package_as_populated() =>
            PinOf(_sampleResolution).Should().Be(ExpectedPin(_sample, RestoreManifest.PopulatedTemplateKind));

        [Test]
        public void It_releases_every_operation_directory() => _operationEntries.Should().BeEmpty();

        [Test]
        public void It_reports_clean_cleanup()
        {
            _minimalResolution
                .Should()
                .BeOfType<DmsArtifactResolution.Resolved>()
                .Which.Cleanup.HasResidue.Should()
                .BeFalse();
            _sampleResolution
                .Should()
                .BeOfType<DmsArtifactResolution.Resolved>()
                .Which.Cleanup.HasResidue.Should()
                .BeFalse();
        }

        [Test]
        public void It_passes_the_readiness_probes() => _reasons.Should().BeEmpty();

        [Test]
        public void It_logs_nothing_at_error_or_above() =>
            _workspace.Logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [TestFixture]
    public class Given_the_allowlist_names_a_version_the_directory_does_not_hold
    {
        private Outcome _outcome = null!;

        [SetUp]
        public async Task Setup() =>
            _outcome = await ResolveInOwnWorkspace(
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace =>
                {
                    DmsDataStoreProvisioningOptions options = WithoutOperationsRoot(workspace);
                    options.Templates![DmsDatabaseTemplate.MinimalWireValue]!.PackageVersion = "1.0.124";
                    return options;
                }
            );

        [Test]
        public void It_derives_the_file_name_from_the_allowlist_alone()
        {
            DmsProvisioningFailure failure = FailureOf(_outcome.Resolution);
            (failure.Code, failure.Category, failure.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.ArtifactMissing,
                        DmsProvisioningFailureCategory.OperatorInspectionRequired,
                        TemplateArtifactCatalog.LocateArtifactStep
                    )
                );
        }

        [Test]
        public void It_reports_clean_cleanup() =>
            _outcome
                .Resolution.Should()
                .BeOfType<DmsArtifactResolution.Failure>()
                .Which.Cleanup.HasResidue.Should()
                .BeFalse();

        [Test]
        public void It_logs_the_refusal_with_the_code_and_the_template() =>
            _outcome
                .Logs.Should()
                .ContainSingle(entry =>
                    entry.EventId == TemplateArtifactCatalog.ArtifactRefused
                    && entry.Level == LogLevel.Warning
                )
                .Which.Fields.Should()
                .Contain(
                    new KeyValuePair<string, object?>("Code", DmsProvisioningFailureCode.ArtifactMissing),
                    new KeyValuePair<string, object?>("Template", DmsDatabaseTemplate.MinimalWireValue)
                );
    }

    [TestFixture]
    public class Given_the_package_is_absent
    {
        private Outcome _packageAbsent = null!;

        [SetUp]
        public async Task Setup() =>
            _packageAbsent = await ResolveInOwnWorkspace(
                workspace => File.Delete(workspace.Build(CatalogWorkspace.MinimalBuilder()).PackagePath),
                WithoutOperationsRoot
            );

        [Test]
        public void It_reports_a_missing_package()
        {
            DmsProvisioningFailure failure = FailureOf(_packageAbsent.Resolution);
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be((DmsProvisioningFailureCode.ArtifactMissing, TemplateArtifactCatalog.LocateArtifactStep));
        }
    }

    [TestFixture]
    public class Given_a_directory_holding_only_the_package
    {
        private CatalogWorkspace _workspace = null!;
        private TestTemplatePackage _minimal = null!;
        private string[] _directoryEntries = [];
        private DmsArtifactResolution _resolution = null!;
        private IReadOnlyList<DmsReadinessReason> _reasons = [];

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _minimal = _workspace.Build(CatalogWorkspace.MinimalBuilder());
            _directoryEntries = Directory.GetFileSystemEntries(_workspace.ArtifactDirectory);
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            _resolution = await catalog.ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None);
            _reasons = (await catalog.ValidateAsync(CancellationToken.None)).Reasons;
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        [Test]
        public void It_holds_no_attestation_and_no_trust_policy() =>
            _directoryEntries.Should().Equal(_minimal.PackagePath);

        [Test]
        public void It_resolves_the_package() =>
            PinOf(_resolution).PackageSha256.Should().Be(_minimal.PackageSha256);

        [Test]
        public void It_reports_the_missing_template_as_the_only_readiness_reason() =>
            _reasons
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match<DmsReadinessReason>(reason =>
                    reason.Code == DmsProvisioningFailureCode.ArtifactMissing
                    && reason.Probe == TemplateArtifactCatalog.CatalogProbeFor(DmsDatabaseTemplate.Sample)
                );
    }

    [TestFixture]
    public class Given_a_package_whose_artifact_disagrees_with_its_manifest
    {
        private CatalogWorkspace _workspace = null!;
        private DmsArtifactResolution _resolution = null!;
        private IReadOnlyList<DmsReadinessReason> _reasons = [];

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            _workspace.Build(
                CatalogWorkspace
                    .MinimalBuilder()
                    .WithManifest(manifest =>
                        manifest["artifactSha256"] = TestTemplatePackageBuilder.Sha256Hex(
                            Encoding.UTF8.GetBytes("-- another dump\n")
                        )
                    )
            );
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            _resolution = await catalog.ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None);
            _reasons = (await catalog.ValidateAsync(CancellationToken.None)).Reasons;
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        [Test]
        public void It_refuses_the_package_before_returning_a_pin()
        {
            DmsProvisioningFailure failure = FailureOf(_resolution);
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be(
                    (DmsProvisioningFailureCode.ArtifactTampered, TemplateArtifactCatalog.VerifyArtifactStep)
                );
        }

        [Test]
        public void It_reports_the_template_as_not_ready() =>
            _reasons
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match<DmsReadinessReason>(reason =>
                    reason.Code == DmsProvisioningFailureCode.ArtifactTampered
                    && reason.Probe == TemplateArtifactCatalog.CatalogProbeFor(DmsDatabaseTemplate.Minimal)
                );

        [Test]
        public void It_releases_every_private_directory() => _workspace.OperationEntries.Should().BeEmpty();
    }

    [TestFixture]
    public class Given_the_resolution_is_cancelled_while_the_artifact_is_verified
    {
        private CatalogWorkspace _workspace = null!;
        private CancellationTokenSource _cancellation = null!;
        private Exception? _failure;
        private int _releases;

        [SetUp]
        public async Task Setup()
        {
            _releases = 0;
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            _cancellation = new CancellationTokenSource();
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            catalog.BeforeVerifyArtifact = _cancellation.Cancel;
            catalog.BeforeRelease = _ => _releases++;
            _failure = await Record.ExceptionAsync(() =>
                catalog.ResolveAsync(DmsDatabaseTemplate.Minimal, _cancellation.Token)
            );
        }

        [TearDown]
        public void TearDown()
        {
            _cancellation.Dispose();
            _workspace.Dispose();
        }

        [Test]
        public void It_passes_the_cancellation_through() =>
            _failure.Should().BeAssignableTo<OperationCanceledException>();

        [Test]
        public void It_releases_the_staged_package_once() => _releases.Should().Be(1);

        [Test]
        public void It_leaves_no_operation_directory() => _workspace.OperationEntries.Should().BeEmpty();
    }

    [TestFixture]
    public class Given_packages_for_both_templates_and_no_trust_policy
    {
        private CatalogWorkspace _workspace = null!;
        private IReadOnlyList<DmsReadinessReason> _reasons = [];
        private IReadOnlyList<TemplateEngineRequirement> _requirements = [];

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            TemplateCatalogValidation validation = await _workspace
                .Catalog()
                .ValidateAsync(CancellationToken.None);
            _reasons = validation.Reasons;
            _requirements = validation.EngineRequirements;
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        [Test]
        public void It_is_ready() => _reasons.Should().BeEmpty();

        [Test]
        public void It_reports_an_engine_requirement_for_each_template() =>
            _requirements.Should().HaveCount(DmsDatabaseTemplate.All.Count);
    }

    [TestFixture]
    public class Given_the_package_disappears_after_it_was_located
    {
        private CatalogWorkspace _workspace = null!;
        private TemplateArtifactStaging _staging = null!;

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            string packagePath = _workspace.Build(CatalogWorkspace.MinimalBuilder()).PackagePath;
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            // After the existence check, before the package is opened.
            catalog.BeforeClaim = () => File.Delete(packagePath);
            _staging = await catalog.StageAsync(
                DmsDatabaseTemplate.Minimal,
                DmsOperationId.New(),
                CancellationToken.None
            );
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        [Test]
        public void It_reports_the_missing_package_in_the_default_category()
        {
            DmsProvisioningFailure failure = _staging
                .Should()
                .BeOfType<TemplateArtifactStaging.Failure>()
                .Subject.Detail;
            (failure.Code, failure.Category, failure.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.ArtifactMissing,
                        DmsProvisioningFailureCategory.OperatorInspectionRequired,
                        TemplateArtifactCatalog.StagePackageStep
                    )
                );
        }
    }

    [TestFixture]
    public class Given_a_malformed_native_mssql_manifest
    {
        [TestCase(
            "\"mssqlPhysicalSchemaVersion\": \"v2\"",
            "\"mssqlPhysicalSchemaVersion\": \"v1\", \"mssqlPhysicalSchemaVersion\": \"v2\""
        )]
        [TestCase(
            "\"documentJsonColumnType\": \"json\"",
            "\"documentJsonColumnType\": \"nvarchar(max)\", \"documentJsonColumnType\": \"json\""
        )]
        [TestCase(
            "\"databaseCompatibilityLevel\": 170",
            "\"databaseCompatibilityLevel\": 90, \"databaseCompatibilityLevel\": 170"
        )]
        [TestCase("\"databaseCompatibilityLevel\": 170", "\"databaseCompatibilityLevel\": [170]")]
        public async Task It_refuses_the_same_manifest_bytes_as_bootstrap_before_server_contact(
            string original,
            string malformed
        )
        {
            string valid = await File.ReadAllTextAsync(
                Path.Combine(CanonicalInventoryHashTests.FixtureDirectory, "restore-manifest.mssql.json")
            );
            valid.Should().Contain(original);
            Outcome outcome = await ResolveInOwnWorkspace(
                workspace =>
                    workspace.Build(
                        CatalogWorkspace
                            .MinimalBuilder(mssql: true)
                            .WithManifestText(valid.Replace(original, malformed, StringComparison.Ordinal))
                    ),
                workspace =>
                    workspace.Options(
                        provider: DmsDataStoreProvisioningOptions.MssqlProvider,
                        minimalPackageId: RestoreManifestSample.MssqlPackageId
                    )
            );
            DmsProvisioningFailure failure = FailureOf(outcome.Resolution);
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be((DmsProvisioningFailureCode.ManifestInvalid, TemplateArtifactCatalog.ReadPackageStep));
            outcome.OperationEntries.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_packages_that_violate_the_package_contract
    {
        private Outcome _notAZip = null!;
        private Outcome _invalidManifest = null!;
        private Outcome _legacyMssql = null!;
        private Outcome _manifestNamesAnotherVersion = null!;

        [SetUp]
        public async Task Setup()
        {
            _notAZip = await ResolveInOwnWorkspace(workspace =>
                workspace.Build(
                    CatalogWorkspace.MinimalBuilder().WithRawPackageBytes(Encoding.UTF8.GetBytes("not a zip"))
                )
            );
            _legacyMssql = await ResolveInOwnWorkspace(
                workspace =>
                    workspace.Build(
                        CatalogWorkspace
                            .MinimalBuilder(mssql: true)
                            .WithManifest(manifest =>
                            {
                                manifest["version"] = 1;
                                manifest.Remove("mssqlPhysicalSchemaVersion");
                                manifest["documentJsonColumnType"] = "nvarchar(max)";
                            })
                    ),
                workspace =>
                    workspace.Options(
                        provider: DmsDataStoreProvisioningOptions.MssqlProvider,
                        minimalPackageId: RestoreManifestSample.MssqlPackageId
                    )
            );
            _invalidManifest = await ResolveInOwnWorkspace(workspace =>
                workspace.Build(CatalogWorkspace.MinimalBuilder().WithManifestText("{}"))
            );
            _manifestNamesAnotherVersion = await ResolveInOwnWorkspace(workspace =>
                workspace.Build(
                    CatalogWorkspace
                        .MinimalBuilder()
                        .WithManifest(manifest => manifest["packageVersion"] = "9.9.9")
                )
            );
        }

        [Test]
        public void It_refuses_a_package_that_is_not_a_zip_as_manifest_invalid()
        {
            DmsProvisioningFailure failure = FailureOf(_notAZip.Resolution);
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be((DmsProvisioningFailureCode.ManifestInvalid, TemplateArtifactCatalog.ReadPackageStep));
        }

        [Test]
        public void It_refuses_a_manifest_outside_the_contract_with_the_reader_in_the_type_chain()
        {
            DmsProvisioningFailure failure = FailureOf(_invalidManifest.Resolution);
            using AssertionScope scope = new();
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be((DmsProvisioningFailureCode.ManifestInvalid, TemplateArtifactCatalog.ReadPackageStep));
            failure.Diagnostic.ExceptionTypeChain.Should().EndWith(typeof(RestoreManifestException).FullName);
        }

        [Test]
        public void It_refuses_a_legacy_mssql_template_during_package_read()
        {
            DmsProvisioningFailure failure = FailureOf(_legacyMssql.Resolution);
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.ManifestInvalid,
                        TemplateArtifactCatalog.ReadPackageStep + ".LegacyMssqlTemplate"
                    )
                );
            failure.Summary.Should().Contain("Pin a verified native v2 template").And.Contain("reprovision");
            _legacyMssql.OperationEntries.Should().BeEmpty();
        }

        [Test]
        public void It_refuses_a_manifest_naming_another_identity_as_manifest_mismatch()
        {
            DmsProvisioningFailure failure = FailureOf(_manifestNamesAnotherVersion.Resolution);
            (failure.Code, failure.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.ManifestMismatch,
                        TemplateArtifactCatalog.MatchPackageIdentityStep
                    )
                );
        }

        [Test]
        public void It_releases_the_operation_directory_on_every_refusal()
        {
            _notAZip.OperationEntries.Should().BeEmpty();
            _invalidManifest.OperationEntries.Should().BeEmpty();
            _manifestNamesAnotherVersion.OperationEntries.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_each_configuration_comparison_of_step_six
    {
        private static readonly Dictionary<
            string,
            (
                Action<CatalogWorkspace> Arrange,
                Func<CatalogWorkspace, DmsDataStoreProvisioningOptions>? Options,
                DmsDatabaseTemplate Template
            )
        > _refused = new()
        {
            ["engine"] = (
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder(mssql: true)),
                workspace => workspace.Options(minimalPackageId: RestoreManifestSample.MssqlPackageId),
                DmsDatabaseTemplate.Minimal
            ),
            ["kind: the Minimal package allowlisted under Sample"] = (
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace => workspace.Options(samplePackageId: CatalogWorkspace.MinimalPackageId),
                DmsDatabaseTemplate.Sample
            ),
            ["data standard declared by the manifest"] = (
                workspace => workspace.Build(Mutated(manifest => manifest["dataStandardVersion"] = "5.3.0")),
                null,
                DmsDatabaseTemplate.Minimal
            ),
            ["data standard expected by the deployment"] = (
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace =>
                    Expecting(workspace, compatibility => compatibility.DataStandardVersion = "6.1.0"),
                DmsDatabaseTemplate.Minimal
            ),
            ["effective schema hash"] = (
                workspace =>
                    workspace.Build(Mutated(manifest => manifest["effectiveSchemaHash"] = _otherHash)),
                null,
                DmsDatabaseTemplate.Minimal
            ),
            ["projects: the deployment serves fewer"] = (
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace => Expecting(workspace, compatibility => compatibility.Projects = ["edfi"]),
                DmsDatabaseTemplate.Minimal
            ),
            ["projects: the manifest declares more"] = (
                workspace =>
                    workspace.Build(
                        Mutated(manifest => manifest["projects"] = new JsonArray("edfi", "tpdm", "sample"))
                    ),
                null,
                DmsDatabaseTemplate.Minimal
            ),
            ["api schema format version expected"] = (
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace =>
                    Expecting(workspace, compatibility => compatibility.ApiSchemaFormatVersion = "2.0.0"),
                DmsDatabaseTemplate.Minimal
            ),
            ["relational mapping version expected"] = (
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace =>
                    Expecting(workspace, compatibility => compatibility.RelationalMappingVersion = "v3"),
                DmsDatabaseTemplate.Minimal
            ),
            ["document json column type"] = (
                workspace =>
                    workspace.Build(Mutated(manifest => manifest["documentJsonColumnType"] = "json")),
                null,
                DmsDatabaseTemplate.Minimal
            ),
            ["order: data standard before the hash"] = (
                workspace =>
                    workspace.Build(
                        Mutated(manifest =>
                        {
                            manifest["dataStandardVersion"] = "5.3.0";
                            manifest["effectiveSchemaHash"] = _otherHash;
                        })
                    ),
                null,
                DmsDatabaseTemplate.Minimal
            ),
        };

        private static readonly Dictionary<string, string> _expectedCheck = new()
        {
            ["engine"] = "DatabaseEngine",
            ["kind: the Minimal package allowlisted under Sample"] = "TemplateKind",
            ["data standard declared by the manifest"] = "DataStandardVersion",
            ["data standard expected by the deployment"] = "DataStandardVersion",
            ["effective schema hash"] = "EffectiveSchemaHash",
            ["projects: the deployment serves fewer"] = "Projects",
            ["projects: the manifest declares more"] = "Projects",
            ["api schema format version expected"] = "ApiSchemaFormatVersion",
            ["relational mapping version expected"] = "RelationalMappingVersion",
            ["document json column type"] = "DocumentJsonColumnType",
            ["order: data standard before the hash"] = "DataStandardVersion",
        };

        private readonly Dictionary<string, Outcome> _outcomes = [];
        private Outcome _projectsInAnotherCaseAndOrder = null!;
        private Outcome _optionalExpectationsMet = null!;

        private static TestTemplatePackageBuilder Mutated(Action<JsonObject> mutate) =>
            CatalogWorkspace.MinimalBuilder().WithManifest(mutate);

        private static DmsDataStoreProvisioningOptions Expecting(
            CatalogWorkspace workspace,
            Action<DmsDataStoreProvisioningOptions.CompatibilityExpectations> expect
        )
        {
            DmsDataStoreProvisioningOptions options = workspace.Options();
            expect(options.Compatibility!);
            return options;
        }

        [SetUp]
        public async Task Setup()
        {
            _outcomes.Clear();
            foreach ((string label, var scenario) in _refused)
            {
                _outcomes[label] = await ResolveInOwnWorkspace(
                    scenario.Arrange,
                    scenario.Options,
                    scenario.Template
                );
            }

            _projectsInAnotherCaseAndOrder = await ResolveInOwnWorkspace(
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace => Expecting(workspace, compatibility => compatibility.Projects = ["TPDM", "edfi"])
            );
            _optionalExpectationsMet = await ResolveInOwnWorkspace(
                workspace => workspace.Build(CatalogWorkspace.MinimalBuilder()),
                workspace => Expecting(workspace, compatibility =>
                    {
                        compatibility.ApiSchemaFormatVersion = "1.0.0";
                        compatibility.RelationalMappingVersion = "v2";
                    })
            );
        }

        [Test]
        public void It_refuses_each_mismatch_naming_the_first_failing_check()
        {
            using AssertionScope scope = new();
            foreach ((string label, Outcome outcome) in _outcomes)
            {
                DmsProvisioningFailure failure = FailureOf(outcome.Resolution);
                (failure.Code, failure.Category, failure.Diagnostic.Operation)
                    .Should()
                    .Be(
                        (
                            DmsProvisioningFailureCode.ManifestMismatch,
                            DmsProvisioningFailureCategory.OperatorInspectionRequired,
                            $"{TemplateArtifactCatalog.MatchConfigurationStep}.{_expectedCheck[label]}"
                        ),
                        label
                    );
            }
        }

        [Test]
        public void It_covers_every_comparison() =>
            _outcomes.Keys.Should().BeEquivalentTo(_expectedCheck.Keys);

        [Test]
        public void It_releases_the_operation_directory_on_every_mismatch() =>
            _outcomes.Values.Should().OnlyContain(outcome => outcome.OperationEntries.Length == 0);

        [Test]
        public void It_reports_clean_cleanup_on_every_mismatch() =>
            _outcomes
                .Values.Select(outcome => outcome.Resolution)
                .Should()
                .AllBeOfType<DmsArtifactResolution.Failure>()
                .Which.Should()
                .OnlyContain(failure => !failure.Cleanup.HasResidue);

        [Test]
        public void It_compares_projects_as_a_set_ignoring_case() =>
            _projectsInAnotherCaseAndOrder.Resolution.Should().BeOfType<DmsArtifactResolution.Resolved>();

        [Test]
        public void It_accepts_optional_expectations_the_manifest_meets() =>
            _optionalExpectationsMet.Resolution.Should().BeOfType<DmsArtifactResolution.Resolved>();
    }

    [TestFixture]
    public class Given_both_manifests_agree_with_each_other_but_not_with_the_deployment
    {
        private CatalogWorkspace _workspace = null!;
        private IReadOnlyList<DmsReadinessReason> _hashReasons = [];
        private IReadOnlyList<DmsReadinessReason> _projectReasons = [];

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();

            DmsDataStoreProvisioningOptions otherHash = _workspace.Options();
            otherHash.Compatibility!.EffectiveSchemaHash = _otherHash;
            _hashReasons = (
                await _workspace.Catalog(otherHash).ValidateAsync(CancellationToken.None)
            ).Reasons;

            DmsDataStoreProvisioningOptions otherProjects = _workspace.Options();
            otherProjects.Compatibility!.Projects = ["edfi"];
            _projectReasons = (
                await _workspace.Catalog(otherProjects).ValidateAsync(CancellationToken.None)
            ).Reasons;
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        [Test]
        public void It_is_not_ready_on_the_effective_schema_hash_for_both_templates() =>
            _hashReasons
                .Should()
                .BeEquivalentTo([
                    Reason(DmsDatabaseTemplate.Minimal, "EffectiveSchemaHash"),
                    Reason(DmsDatabaseTemplate.Sample, "EffectiveSchemaHash"),
                ]);

        [Test]
        public void It_is_not_ready_on_the_project_set_for_both_templates() =>
            _projectReasons
                .Should()
                .BeEquivalentTo([
                    Reason(DmsDatabaseTemplate.Minimal, "Projects"),
                    Reason(DmsDatabaseTemplate.Sample, "Projects"),
                ]);

        [Test]
        public void It_releases_every_operation_directory() => _workspace.OperationEntries.Should().BeEmpty();

        private static DmsReadinessReason Reason(DmsDatabaseTemplate template, string check) =>
            new(
                DmsProvisioningFailureCode.ManifestMismatch,
                TemplateArtifactCatalog.CatalogProbeFor(template),
                DmsProvisioningDiagnostic.ForOperation(
                    $"{TemplateArtifactCatalog.MatchConfigurationStep}.{check}"
                )
            );
    }

    [TestFixture]
    public class Given_the_artifact_bytes_change_under_an_identical_manifest
    {
        private CatalogWorkspace _workspace = null!;
        private SpyDmsTargetEngine _engine = null!;
        private DmsTrustedArtifactPin _firstPin = null!;
        private DmsTrustedArtifactPin _secondPin = null!;
        private DmsArtifactResolution _orchestratorResolution = null!;
        private DmsDataStoreCreateResult _createWithFirstPin = null!;

        private sealed class ReadyReadiness : IDmsDataStoreProvisionerReadiness
        {
            public DmsProvisionerReadiness Current { get; } =
                new DmsProvisionerReadiness.Ready(
                    DmsDataStoreProvisioningOptions.PostgresqlProvider,
                    new DateTimeOffset(2026, 11, 6, 0, 0, 0, TimeSpan.Zero)
                );
        }

        private static DmsDataStoreProvisioningService Orchestrator(
            TemplateArtifactCatalog catalog,
            SpyDmsTargetEngine engine
        ) =>
            new(
                new ReadyReadiness(),
                engine,
                catalog,
                Options.Create(new DmsDataStoreProvisioningOptions()),
                ProtectedDatabaseNames.Create("edfi_configurationservice", []),
                new FakeAdminConnectionSource(),
                TimeProvider.System,
                NullLogger<DmsDataStoreProvisioningService>.Instance
            );

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            _firstPin = PinOf(
                await catalog.ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None)
            );

            // The same package rebuilt from different artifact bytes: same schema, inventory, and identity.
            _workspace.Build(
                CatalogWorkspace.MinimalBuilder().WithArtifact(Encoding.UTF8.GetBytes("-- another dump\n"))
            );
            _secondPin = PinOf(
                await catalog.ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None)
            );

            _engine = new SpyDmsTargetEngine();
            DmsDataStoreProvisioningService orchestrator = Orchestrator(catalog, _engine);
            _orchestratorResolution = await orchestrator.ResolveArtifactAsync(
                DmsDatabaseTemplate.Minimal,
                CancellationToken.None
            );
            DmsTargetDatabaseName
                .TryCreate(
                    "EdFi_Ods_Test",
                    ProtectedDatabaseNames.Create("edfi_configurationservice", []),
                    out DmsTargetDatabaseName name
                )
                .Should()
                .Be(DmsTargetNameValidation.Valid);
            _createWithFirstPin = await orchestrator.CreateAsync(
                new DmsDataStoreCreateRequest(DmsDatabaseTemplate.Minimal, name, Guid.NewGuid(), _firstPin),
                CancellationToken.None
            );
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        [Test]
        public void It_pins_a_different_artifact() => _secondPin.Should().NotBe(_firstPin);

        [Test]
        public void It_differs_only_in_the_package_and_artifact_hashes() =>
            (
                _secondPin with
                {
                    PackageSha256 = _firstPin.PackageSha256,
                    ArtifactSha256 = _firstPin.ArtifactSha256,
                }
            )
                .Should()
                .Be(_firstPin);

        [Test]
        public void It_resolves_the_current_pin_through_the_orchestrator() =>
            PinOf(_orchestratorResolution).Should().Be(_secondPin);

        [Test]
        public void It_refuses_a_create_presenting_the_earlier_pin()
        {
            DmsProvisioningFailure failure = _createWithFirstPin
                .Should()
                .BeOfType<DmsDataStoreCreateResult.Failure>()
                .Subject.Detail;
            failure.Code.Should().Be(DmsProvisioningFailureCode.ArtifactChangedSinceCreate);
        }

        [Test]
        public void It_touches_no_engine_and_leaves_no_files()
        {
            _engine.Calls.Should().BeEmpty();
            _workspace.OperationEntries.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_the_claim_is_refused
    {
        private CatalogWorkspace _workspace = null!;
        private DmsOperationId _takenId;
        private DmsOperationId _racedId;
        private string _takenFilePath = null!;
        private string _racedFilePath = null!;
        private DmsArtifactResolution _rootMissing = null!;
        private TemplateArtifactStaging _nameTaken = null!;
        private TemplateArtifactStaging _nameRaced = null!;
        private LogEntry[] _residueLogs = [];

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            _rootMissing = await _workspace
                .Catalog(WithoutOperationsRoot(_workspace))
                .ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None);

            // An entry of the generated name held before the operation starts.
            _takenId = DmsOperationId.New();
            _takenFilePath = PlantForeignEntry(_takenId);
            _nameTaken = await _workspace
                .Catalog()
                .StageAsync(DmsDatabaseTemplate.Minimal, _takenId, CancellationToken.None);

            // A competitor that wins the name after every check and immediately before the claim.
            _racedId = DmsOperationId.New();
            TemplateArtifactCatalog raced = _workspace.Catalog();
            raced.BeforeClaim = () => _racedFilePath = PlantForeignEntry(_racedId);
            _nameRaced = await raced.StageAsync(
                DmsDatabaseTemplate.Minimal,
                _racedId,
                CancellationToken.None
            );

            _residueLogs =
            [
                .. _workspace.Logger.Entries.Where(entry =>
                    entry.EventId == TemplateArtifactCatalog.ResidueLeft
                ),
            ];
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        private string PlantForeignEntry(DmsOperationId operationId)
        {
            string taken = _workspace.OperationDirectoryPathOf(operationId);
            Directory.CreateDirectory(taken);
            string foreignFilePath = Path.Combine(taken, "foreign.txt");
            File.WriteAllText(foreignFilePath, "not ours");
            return foreignFilePath;
        }

        private static void ShouldBeTransientWithoutResidue(TemplateArtifactStaging staging)
        {
            TemplateArtifactStaging.Failure failure = staging
                .Should()
                .BeOfType<TemplateArtifactStaging.Failure>()
                .Subject;
            using AssertionScope scope = new();
            (failure.Detail.Code, failure.Detail.Category, failure.Detail.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.StagingFailed,
                        DmsProvisioningFailureCategory.Transient,
                        TemplateArtifactCatalog.StagePackageStep
                    )
                );
            failure.Detail.Diagnostic.ExceptionTypeChain.Should().Be(typeof(IOException).FullName);
            failure.Cleanup.HasResidue.Should().BeFalse();
        }

        [Test]
        public void It_reports_a_missing_root_as_transient_staging_failure()
        {
            DmsProvisioningFailure failure = FailureOf(_rootMissing);
            using AssertionScope scope = new();
            (failure.Code, failure.Category, failure.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.StagingFailed,
                        DmsProvisioningFailureCategory.Transient,
                        TemplateArtifactCatalog.StagePackageStep
                    )
                );
            failure.Diagnostic.ExceptionTypeChain.Should().Be(typeof(DirectoryNotFoundException).FullName);
        }

        [Test]
        public void It_refuses_a_name_already_held_without_residue() =>
            ShouldBeTransientWithoutResidue(_nameTaken);

        [Test]
        public void It_refuses_a_name_a_competitor_won_at_the_claim_without_residue() =>
            ShouldBeTransientWithoutResidue(_nameRaced);

        [Test]
        public void It_leaves_the_foreign_entries_untouched()
        {
            File.ReadAllText(_takenFilePath).Should().Be("not ours");
            File.ReadAllText(_racedFilePath).Should().Be("not ours");
        }

        [Test]
        public void It_logs_no_residue_for_a_directory_it_did_not_claim() => _residueLogs.Should().BeEmpty();
    }

    /// <summary>
    /// CAR-001: the claim succeeds but securing the directory fails. The directory was this operation's own, so
    /// the refusal releases it: a released directory leaves a clean report, and one whose deletion is blocked is
    /// reported and logged as residue rather than lost. The blocked directory gets a sentinel before the trap so its
    /// recursive deletion must unlink an entry; an empty directory needs only its parent's write permission.
    /// </summary>
    [TestFixture]
    public class Given_the_claimed_directory_cannot_be_secured
    {
        private CatalogWorkspace _workspace = null!;
        private DeletionTrap? _trap;
        private DmsOperationId _releasedId;
        private DmsOperationId _blockedId;
        private TemplateArtifactStaging _released = null!;
        private TemplateArtifactStaging _blocked = null!;
        private LogEntry[] _residueLogs = [];

        [SetUp]
        public async Task Setup()
        {
            if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
            {
                Assert.Ignore("A privileged process may unlink in a read-only directory.");
            }

            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();

            _releasedId = DmsOperationId.New();
            TemplateArtifactCatalog releasing = _workspace.Catalog();
            releasing.AfterClaim = _ => throw new IOException("injected");
            _released = await releasing.StageAsync(
                DmsDatabaseTemplate.Minimal,
                _releasedId,
                CancellationToken.None
            );

            _blockedId = DmsOperationId.New();
            TemplateArtifactCatalog blocking = _workspace.Catalog();
            blocking.AfterClaim = path =>
            {
                File.WriteAllText(Path.Combine(path, "sentinel"), "");
                _trap = new DeletionTrap(path);
                throw new IOException("injected");
            };
            _blocked = await blocking.StageAsync(
                DmsDatabaseTemplate.Minimal,
                _blockedId,
                CancellationToken.None
            );

            _residueLogs =
            [
                .. _workspace.Logger.Entries.Where(entry =>
                    entry.EventId == TemplateArtifactCatalog.ResidueLeft
                ),
            ];
        }

        [TearDown]
        public void TearDown()
        {
            _trap?.Dispose();
            _workspace?.Dispose();
        }

        private static TemplateArtifactStaging.Failure ShouldBeTransientStagingFailure(
            TemplateArtifactStaging staging
        )
        {
            TemplateArtifactStaging.Failure failure = staging
                .Should()
                .BeOfType<TemplateArtifactStaging.Failure>()
                .Subject;
            using AssertionScope scope = new();
            (failure.Detail.Code, failure.Detail.Category, failure.Detail.Diagnostic.Operation)
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.StagingFailed,
                        DmsProvisioningFailureCategory.Transient,
                        TemplateArtifactCatalog.StagePackageStep
                    )
                );
            failure.Detail.Diagnostic.ExceptionTypeChain.Should().Be(typeof(IOException).FullName);
            return failure;
        }

        [Test]
        public void It_refuses_and_reports_a_released_directory_as_clean() =>
            ShouldBeTransientStagingFailure(_released).Cleanup.HasResidue.Should().BeFalse();

        [Test]
        public void It_deletes_the_released_directory() =>
            Directory.Exists(_workspace.OperationDirectoryPathOf(_releasedId)).Should().BeFalse();

        [Test]
        public void It_reports_the_directory_it_could_not_delete_as_residue() =>
            ShouldBeTransientStagingFailure(_blocked)
                .Cleanup.Residue.Should()
                .Equal(
                    new DmsCleanupResidue(
                        DmsResidueKind.OperationDirectory,
                        PrivateOperationDirectory.NamePrefix + _blockedId.Value
                    )
                );

        [Test]
        public void It_leaves_the_blocked_directory_in_place() =>
            Directory.Exists(_workspace.OperationDirectoryPathOf(_blockedId)).Should().BeTrue();

        [Test]
        public void It_logs_the_residue_once() => _residueLogs.Should().HaveCount(1);
    }

    /// <summary>
    /// H-03: an operations root another identity could replace entries in is a configuration defect. An operation is
    /// refused before anything is staged (so before any replay) as <c>StagingFailed</c> for inspection, naming the check
    /// and reason only; startup validation reports the same refusal for every template; with the sticky bit added the
    /// same root resolves.
    /// </summary>
    [TestFixture]
    [Platform(Exclude = "Win")]
    public class Given_an_operations_root_another_identity_could_replace
    {
        private CatalogWorkspace _workspace = null!;
        private DmsArtifactResolution _refused = null!;
        private TemplateCatalogValidation _startup = null!;
        private string[] _entriesAfterRefusal = [];
        private DmsArtifactResolution _sticky = null!;

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            UnixFileMode everyone =
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupWrite
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherWrite
                | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(_workspace.OperationsRoot, everyone);
            _refused = await _workspace
                .Catalog()
                .ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None);
            _startup = await _workspace.Catalog().ValidateAsync(CancellationToken.None);
            _entriesAfterRefusal = _workspace.OperationEntries;

            File.SetUnixFileMode(_workspace.OperationsRoot, everyone | UnixFileMode.StickyBit);
            _sticky = await _workspace
                .Catalog()
                .ResolveAsync(DmsDatabaseTemplate.Minimal, CancellationToken.None);
        }

        [TearDown]
        public void TearDown() => _workspace.Dispose();

        private static readonly string _operation =
            TemplateArtifactCatalog.StagePackageStep
            + "."
            + TemplateArtifactCatalog.OperationRootUnsafeCheck
            + "."
            + nameof(UnsafeOperationRootReason.ReplaceableEntries);

        [Test]
        public void It_refuses_the_operation_for_inspection_naming_the_check_and_reason()
        {
            DmsProvisioningFailure failure = FailureOf(_refused);
            (
                failure.Code,
                failure.Category,
                failure.Diagnostic.Operation,
                failure.Diagnostic.ExceptionTypeChain
            )
                .Should()
                .Be(
                    (
                        DmsProvisioningFailureCode.StagingFailed,
                        DmsProvisioningFailureCategory.OperatorInspectionRequired,
                        _operation,
                        typeof(UnsafeOperationRootException).FullName!
                    )
                );
        }

        [Test]
        public void It_stages_nothing_under_the_refused_root() => _entriesAfterRefusal.Should().BeEmpty();

        [Test]
        public void It_reports_the_refusal_at_startup_for_every_template() =>
            _startup
                .Reasons.Select(reason => (reason.Code, reason.Diagnostic!.Operation))
                .Should()
                .Equal(
                    DmsDatabaseTemplate.All.Select(_ =>
                        (DmsProvisioningFailureCode.StagingFailed, _operation)
                    )
                );

        [Test]
        public void It_resolves_once_the_root_is_sticky() =>
            _sticky.Should().BeOfType<DmsArtifactResolution.Resolved>();
    }

    [TestFixture]
    public class Given_the_operation_root_setting
    {
        private string _defaultRoot = null!;
        private string _configuredRoot = null!;

        [SetUp]
        public void Setup()
        {
            _defaultRoot = TemplateArtifactCatalog.OperationRootDirectoryFor(
                new DmsDataStoreProvisioningOptions()
            );
            _configuredRoot = TemplateArtifactCatalog.OperationRootDirectoryFor(
                new DmsDataStoreProvisioningOptions
                {
                    OperationDirectory = Path.GetTempPath() + "dms-operations" + Path.DirectorySeparatorChar,
                }
            );
        }

        [Test]
        public void It_defaults_to_the_process_temp_path() =>
            _defaultRoot.Should().Be(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));

        [Test]
        public void It_uses_the_configured_directory_without_a_trailing_separator() =>
            _configuredRoot.Should().Be(Path.Combine(Path.GetTempPath(), "dms-operations"));
    }

    /// <summary>
    /// Step 4.9 review: the startup validation reports the <c>engineVersion</c> of each manifest it read,
    /// per template, and nothing for a template that did not resolve.
    /// </summary>
    [TestFixture]
    public class Given_templates_whose_manifests_declare_engine_versions
    {
        private CatalogWorkspace _both = null!;
        private CatalogWorkspace _minimalOnly = null!;
        private TemplateCatalogValidation _bothValidation = null!;
        private TemplateCatalogValidation _minimalOnlyValidation = null!;

        [SetUp]
        public async Task Setup()
        {
            _both = new CatalogWorkspace();
            _both.Build(CatalogWorkspace.MinimalBuilder());
            _both.Build(
                CatalogWorkspace.SampleBuilder().WithManifest(manifest => manifest["engineVersion"] = "17.1")
            );
            _bothValidation = await _both.Catalog().ValidateAsync(CancellationToken.None);

            _minimalOnly = new CatalogWorkspace();
            _minimalOnly.Build(CatalogWorkspace.MinimalBuilder());
            _minimalOnlyValidation = await _minimalOnly.Catalog().ValidateAsync(CancellationToken.None);
        }

        [TearDown]
        public void TearDown()
        {
            _both.Dispose();
            _minimalOnly.Dispose();
        }

        [Test]
        public void It_passes_the_probes_for_both() => _bothValidation.Reasons.Should().BeEmpty();

        [Test]
        public void It_reports_each_templates_own_engine_version() =>
            _bothValidation
                .EngineRequirements.Should()
                .Equal(
                    new TemplateEngineRequirement(DmsDatabaseTemplate.Minimal, "16.8"),
                    new TemplateEngineRequirement(DmsDatabaseTemplate.Sample, "17.1")
                );

        [Test]
        public void It_reports_no_engine_version_for_a_template_that_did_not_resolve()
        {
            _minimalOnlyValidation
                .EngineRequirements.Should()
                .Equal(new TemplateEngineRequirement(DmsDatabaseTemplate.Minimal, "16.8"));
            _minimalOnlyValidation
                .Reasons.Should()
                .ContainSingle()
                .Which.Probe.Should()
                .Be(TemplateArtifactCatalog.CatalogProbeFor(DmsDatabaseTemplate.Sample));
        }
    }

    /// <summary>
    /// R001: both templates resolve, but the release of each probe's private directory fails. Startup
    /// reports each template's catalog probe as <c>StagingFailed</c> at the fixed release step, with nothing taken
    /// from the residue, and keeps the engine requirement of each resolved manifest.
    /// </summary>
    [TestFixture]
    public class Given_startup_validation_whose_probe_directories_cannot_be_released
    {
        private CatalogWorkspace _workspace = null!;
        private readonly List<DeletionTrap> _traps = [];
        private TemplateCatalogValidation _validation = null!;

        [SetUp]
        public async Task Setup()
        {
            _workspace = new CatalogWorkspace();
            _workspace.BuildBoth();
            TemplateArtifactCatalog catalog = _workspace.Catalog();
            catalog.BeforeRelease = directory => _traps.Add(new DeletionTrap(directory.Path));
            _validation = await catalog.ValidateAsync(CancellationToken.None);
        }

        [TearDown]
        public void TearDown()
        {
            _traps.ForEach(trap => trap.Dispose());
            _workspace.Dispose();
        }

        [Test]
        public void It_reports_the_release_failure_under_each_templates_catalog_probe() =>
            _validation
                .Reasons.Should()
                .Equal(
                    DmsDatabaseTemplate.All.Select(template => new DmsReadinessReason(
                        DmsProvisioningFailureCode.StagingFailed,
                        TemplateArtifactCatalog.CatalogProbeFor(template),
                        DmsProvisioningDiagnostic.ForOperation(
                            TemplateArtifactCatalog.ReleaseOperationDirectoryStep
                        )
                    ))
                );

        [Test]
        public void It_keeps_the_engine_requirement_of_each_resolved_manifest() =>
            _validation
                .EngineRequirements.Should()
                .Equal(
                    new TemplateEngineRequirement(DmsDatabaseTemplate.Minimal, "16.8"),
                    new TemplateEngineRequirement(DmsDatabaseTemplate.Sample, "16.8")
                );

        [Test]
        public void It_left_both_probe_directories_for_the_operator() =>
            _workspace.OperationEntries.Should().HaveCount(2);
    }
}
