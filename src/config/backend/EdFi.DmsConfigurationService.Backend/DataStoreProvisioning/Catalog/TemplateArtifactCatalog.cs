// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning.Manifest;
using EdFi.DmsConfigurationService.Backend.DataStoreProvisioning.Packaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EdFi.DmsConfigurationService.Backend.DataStoreProvisioning.Catalog;

/// <summary>
/// The local directory catalog (D-3) and the artifact resolution, with no server contact. For a
/// template it takes the allowlist entry from configuration, locates <c>&lt;PackageId&gt;.&lt;Version&gt;.nupkg</c>
/// under <c>ArtifactDirectory</c> by those names alone and hands the package to
/// <see cref="TemplatePackageStager"/>, which copies it into the operation's private directory, hashes the
/// copy, opens the archive, and enforces the entry rules and the manifest contract. The catalog then performs the remaining configuration comparisons
/// in that order (engine, template kind, Data Standard version, effective schema hash, project set, the
/// optional format and mapping expectations, the <c>DocumentJson</c> baseline type) and builds the pin.
/// Every refusal is one failure code with a fixed operation name that says which check failed and never a
/// value from a file, and every path that releases the private directory reports what it could not remove
/// as residue. The directory root is <c>OperationDirectory</c> when configured, else the process temp path;
/// the catalog never creates the root and never touches an entry it did not claim.
/// </summary>
public sealed class TemplateArtifactCatalog : ITemplateArtifactCatalog
{
    public const string PackageExtension = ".nupkg";

    // Fixed step names carried in DmsProvisioningDiagnostic.Operation; a check name follows a dot.
    public const string LocateArtifactStep = "LocateArtifact";
    public const string StagePackageStep = "StagePackage";
    public const string ReadPackageStep = "ReadPackage";
    public const string MatchPackageIdentityStep = "MatchPackageIdentity";
    public const string MatchConfigurationStep = "MatchConfiguration";
    public const string ExtractArtifactStep = "ExtractArtifact";

    /// <summary>The step that hashes the artifact inside the private copy, without extracting it, before a resolution or a pin.</summary>
    public const string VerifyArtifactStep = "VerifyArtifact";

    /// <summary>
    /// The startup step reported when a template resolved but the release of its probe's private
    /// directory left residue; what remains is logged by generated name, never reported here.
    /// </summary>
    public const string ReleaseOperationDirectoryStep = "ReleaseOperationDirectory";

    /// <summary>The check name reported, with the reason, when the operation root lets another identity replace the operation directory.</summary>
    public const string OperationRootUnsafeCheck = "OperationRootUnsafe";

    /// <summary>The readiness probe name for one template: <c>Catalog.&lt;wire value&gt;</c>.</summary>
    public static string CatalogProbeFor(DmsDatabaseTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return "Catalog." + template.WireValue;
    }

    internal static readonly EventId ArtifactRefused = new(1438_20, nameof(ArtifactRefused));
    internal static readonly EventId ResidueLeft = new(1438_21, nameof(ResidueLeft));
    internal static readonly EventId CredentialResidue = new(1438_22, nameof(CredentialResidue));

    private static readonly string[] _extractedArtifactFileNames =
    [
        StagedTemplatePackage.ArtifactBaseName
            + RestoreManifest.ArtifactExtensionFor(RestoreManifest.PostgresqlEngine),
        StagedTemplatePackage.ArtifactBaseName
            + RestoreManifest.ArtifactExtensionFor(RestoreManifest.MssqlEngine),
    ];

    private readonly DmsDataStoreProvisioningOptions _options;
    private readonly ILogger<TemplateArtifactCatalog> _logger;

    public TemplateArtifactCatalog(
        IOptions<DmsDataStoreProvisioningOptions> options,
        ILogger<TemplateArtifactCatalog> logger
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options.Value;
        _logger = logger;
        OperationRootDirectory = OperationRootDirectoryFor(_options);
    }

    /// <summary>The directory every operation's private directory is claimed under.</summary>
    public string OperationRootDirectory { get; }

    /// <summary>Test seam: runs immediately before the operation directory is claimed, where a competing creator can take the name.</summary>
    internal Action? BeforeClaim { get; set; }

    /// <summary>Test seam: runs after a successful claim and before the directory is secured, where a test can make securing it fail.</summary>
    internal Action<string>? AfterClaim { get; set; }

    /// <summary>Test seam: runs immediately before an operation directory is released, where a test can make its deletion fail.</summary>
    internal Action<PrivateOperationDirectory>? BeforeRelease { get; set; }

    /// <summary>Test seam: runs after a resolution staged its package and before the artifact is verified, where a test can cancel it.</summary>
    internal Action? BeforeVerifyArtifact { get; set; }

    /// <summary><c>OperationDirectory</c> when configured, else the process temp path, without a trailing separator.</summary>
    public static string OperationRootDirectoryFor(DmsDataStoreProvisioningOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string root = string.IsNullOrWhiteSpace(options.OperationDirectory)
            ? Path.GetTempPath()
            : options.OperationDirectory;
        return Path.TrimEndingDirectorySeparator(root);
    }

    public async Task<DmsArtifactResolution> ResolveAsync(
        DmsDatabaseTemplate template,
        CancellationToken cancellationToken
    ) => (await ResolveWithManifestAsync(template, cancellationToken)).Resolution;

    /// <summary>
    /// The resolution, and on success the <c>engineVersion</c> of the manifest it read, read before the
    /// private directory is released.
    /// </summary>
    private async Task<(DmsArtifactResolution Resolution, string? EngineVersion)> ResolveWithManifestAsync(
        DmsDatabaseTemplate template,
        CancellationToken cancellationToken
    )
    {
        TemplateArtifactStaging staging = await StageAsync(template, DmsOperationId.New(), cancellationToken);
        switch (staging)
        {
            case TemplateArtifactStaging.Failure failure:
                return (new DmsArtifactResolution.Failure(failure.Detail, failure.Cleanup), null);
            case TemplateArtifactStaging.Staged staged:
                // The artifact is hashed against the manifest without being extracted, so neither readiness
                // nor a new pin accepts a package whose artifact disagrees with its manifest. The pin is then
                // complete, and the private directory goes now.
                DmsProvisioningFailure? artifactFailure;
                try
                {
                    BeforeVerifyArtifact?.Invoke();
                    artifactFailure = await staged.Artifact.VerifyArtifactAsync(cancellationToken);
                }
                catch (Exception)
                {
                    // Cancellation, or anything else verification does not classify, still closes the
                    // package handle and deletes the private directory; the release logs what remains.
                    staged.Artifact.Release();
                    throw;
                }

                if (artifactFailure is not null)
                {
                    return (
                        new DmsArtifactResolution.Failure(
                            artifactFailure,
                            new DmsCleanupReport(staged.Artifact.Release())
                        ),
                        null
                    );
                }

                DmsTrustedArtifactPin pin = staged.Artifact.Pin;
                string engineVersion = staged.Artifact.Manifest.EngineVersion;
                IReadOnlyList<DmsCleanupResidue> residue = staged.Artifact.Release();
                return (
                    new DmsArtifactResolution.Resolved(pin, new DmsCleanupReport(residue)),
                    engineVersion
                );
            default:
                throw new InvalidOperationException("Unknown artifact staging result.");
        }
    }

    public async Task<TemplateArtifactStaging> StageAsync(
        DmsDatabaseTemplate template,
        DmsOperationId operationId,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(template);
        (string packageId, string packageVersion) = AllowlistEntryFor(template);

        // The file name derives from the allowlist alone; the request contributes the template only.
        string packagePath = Path.Combine(
            ArtifactDirectory,
            packageId + "." + packageVersion + PackageExtension
        );
        if (!File.Exists(packagePath))
        {
            return Refused(template, Failure(DmsProvisioningFailureCode.ArtifactMissing, LocateArtifactStep));
        }

        // D-5: the claim is this operation's ownership of the directory. A refused claim, whether an
        // entry already holds the generated name or the root is unusable, created nothing, so nothing is released
        // or reported, and the entry that won the name is never touched. A claim that succeeded but could not be
        // secured created the directory, so it is released and what remains is reported.
        PrivateOperationDirectory directory;
        try
        {
            directory = PrivateOperationDirectory.Create(
                OperationRootDirectory,
                operationId,
                BeforeClaim,
                AfterClaim
            );
        }
        catch (OperationDirectorySetupException exception)
        {
            IReadOnlyList<DmsCleanupResidue> setupResidue = ReleaseClaimed(exception.Directory);
            return Refused(
                template,
                Failure(
                    DmsProvisioningFailureCode.StagingFailed,
                    StagePackageStep,
                    exception.InnerException ?? exception
                ),
                new DmsCleanupReport(setupResidue)
            );
        }
        catch (UnsafeOperationRootException exception)
        {
            // A configuration defect, not contention: retrying cannot help until the operator changes the root.
            return Refused(
                template,
                DmsProvisioningFailure.Create(
                    DmsProvisioningFailureCode.StagingFailed,
                    DmsProvisioningFailureCategory.OperatorInspectionRequired,
                    DmsProvisioningDiagnostic.From(
                        exception,
                        StagePackageStep + "." + OperationRootUnsafeCheck + "." + exception.Reason
                    )
                )
            );
        }
        catch (IOException exception)
        {
            return Refused(
                template,
                Failure(DmsProvisioningFailureCode.StagingFailed, StagePackageStep, exception)
            );
        }
        catch (UnauthorizedAccessException exception)
        {
            return Refused(
                template,
                Failure(DmsProvisioningFailureCode.StagingFailed, StagePackageStep, exception)
            );
        }

        (
            StagedTemplatePackage? staged,
            DmsProvisioningFailure? stagingFailure,
            IReadOnlyList<DmsCleanupResidue> stagingResidue
        ) = await StagePrivatelyAsync(directory, packagePath, packageId, packageVersion, cancellationToken);
        if (staged is null)
        {
            return Refused(template, stagingFailure!, new DmsCleanupReport(stagingResidue));
        }

        // The stager proved the manifest and the nuspec name the allowlisted identity; the rest
        // compares the manifest with this deployment's configuration.
        TrustedTemplateArtifact artifact = new(
            staged,
            PinFor(staged, packageId, packageVersion),
            BeforeRelease,
            _logger
        );
        string? mismatch = FirstConfigurationMismatch(staged.Manifest, template, packageId);
        if (mismatch is null)
        {
            return new TemplateArtifactStaging.Staged(artifact);
        }

        IReadOnlyList<DmsCleanupResidue> residue = artifact.Release();
        return Refused(
            template,
            Failure(DmsProvisioningFailureCode.ManifestMismatch, MatchConfigurationStep + "." + mismatch),
            new DmsCleanupReport(residue)
        );
    }

    /// <summary>
    /// Through the stager, into a directory this catalog claimed: the staged package, or the
    /// classified refusal together with whatever the release of that directory could not delete, which is this
    /// operation's residue (reported in the result and, on cancellation, in the log alone).
    /// </summary>
    private async Task<(
        StagedTemplatePackage? Staged,
        DmsProvisioningFailure? Failure,
        IReadOnlyList<DmsCleanupResidue> Residue
    )> StagePrivatelyAsync(
        PrivateOperationDirectory directory,
        string packagePath,
        string packageId,
        string packageVersion,
        CancellationToken cancellationToken
    )
    {
        StagedTemplatePackage? staged = null;
        DmsProvisioningFailure? failure = null;
        IReadOnlyList<DmsCleanupResidue> residue = [];
        try
        {
            staged = await TemplatePackageStager.StageAsync(
                directory,
                packagePath,
                packageId,
                packageVersion,
                cancellationToken
            );
        }
        catch (TemplatePackageException exception)
        {
            failure = FailureFor(exception);
        }
        catch (FileNotFoundException exception)
        {
            failure = Failure(DmsProvisioningFailureCode.ArtifactMissing, StagePackageStep, exception);
        }
        catch (IOException exception)
        {
            failure = Failure(DmsProvisioningFailureCode.StagingFailed, StagePackageStep, exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            failure = Failure(DmsProvisioningFailureCode.StagingFailed, StagePackageStep, exception);
        }
        finally
        {
            if (staged is null)
            {
                residue = ReleaseClaimed(directory);
            }
        }

        return (staged, failure, residue);
    }

    /// <summary>Releases a directory this catalog claimed: deletes it on a best-effort basis and reports what remains.</summary>
    private IReadOnlyList<DmsCleanupResidue> ReleaseClaimed(PrivateOperationDirectory directory)
    {
        BeforeRelease?.Invoke(directory);
        directory.TryDelete();
        IReadOnlyList<DmsCleanupResidue> residue = ResidueUnder(directory.Path);
        LogResidue(_logger, residue, directory.OperationId);
        return residue;
    }

    public async Task<TemplateCatalogValidation> ValidateAsync(CancellationToken cancellationToken)
    {
        List<DmsReadinessReason> reasons = [];
        List<TemplateEngineRequirement> requirements = [];
        foreach (DmsDatabaseTemplate template in DmsDatabaseTemplate.All)
        {
            (DmsArtifactResolution resolution, string? engineVersion) = await ResolveWithManifestAsync(
                template,
                cancellationToken
            );
            if (resolution is DmsArtifactResolution.Failure failure)
            {
                reasons.Add(
                    new DmsReadinessReason(
                        failure.Detail.Code,
                        CatalogProbeFor(template),
                        failure.Detail.Diagnostic
                    )
                );
            }
            else if (engineVersion is not null)
            {
                // The manifest was read, so its engine requirement stands even if the release left residue.
                requirements.Add(new TemplateEngineRequirement(template, engineVersion));
                if (resolution is DmsArtifactResolution.Resolved { Cleanup.HasResidue: true })
                {
                    reasons.Add(
                        new DmsReadinessReason(
                            DmsProvisioningFailureCode.StagingFailed,
                            CatalogProbeFor(template),
                            DmsProvisioningDiagnostic.ForOperation(ReleaseOperationDirectoryStep)
                        )
                    );
                }
            }
        }

        return new TemplateCatalogValidation(reasons, requirements);
    }

    /// <summary>
    /// The failure code and fixed operation a stager, verification, or extraction refusal maps to; an artifact
    /// refusal carries <paramref name="artifactStep"/>.
    /// </summary>
    internal static DmsProvisioningFailure FailureFor(
        TemplatePackageException exception,
        string artifactStep = ExtractArtifactStep
    )
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Defect switch
        {
            TemplatePackageDefect.ManifestInvalid
                when exception.InnerException is RestoreManifestException { IsLegacyMssqlTemplate: true } =>
                DmsProvisioningFailure.ForLegacyMssqlTemplate(
                    DmsProvisioningDiagnostic.From(exception, ReadPackageStep + ".LegacyMssqlTemplate")
                ),
            TemplatePackageDefect.PackageInvalid or TemplatePackageDefect.ManifestInvalid => Failure(
                DmsProvisioningFailureCode.ManifestInvalid,
                ReadPackageStep,
                exception
            ),
            TemplatePackageDefect.IdentityMismatch => Failure(
                DmsProvisioningFailureCode.ManifestMismatch,
                MatchPackageIdentityStep,
                exception
            ),
            TemplatePackageDefect.ArtifactTampered => Failure(
                DmsProvisioningFailureCode.ArtifactTampered,
                artifactStep,
                exception
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(exception), "Unknown template package defect."),
        };
    }

    /// <summary>
    /// What remains of an operation directory after its deletion was attempted, as residue with generated
    /// resource ids: the package copy, an extracted artifact, and the directory itself. Empty when the
    /// directory is gone. Nothing is deleted here.
    /// </summary>
    internal static IReadOnlyList<DmsCleanupResidue> ResidueUnder(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return [];
        }

        string directoryName = Path.GetFileName(directoryPath);
        List<DmsCleanupResidue> residue = [];
        if (File.Exists(Path.Combine(directoryPath, PrivateOperationDirectory.CredentialFileName)))
        {
            residue.Add(
                new DmsCleanupResidue(
                    DmsResidueKind.CredentialFile,
                    directoryName + "/" + PrivateOperationDirectory.CredentialFileName
                )
            );
        }

        if (File.Exists(Path.Combine(directoryPath, StagedTemplatePackage.PackageCopyFileName)))
        {
            residue.Add(
                new DmsCleanupResidue(
                    DmsResidueKind.PackageCopy,
                    directoryName + "/" + StagedTemplatePackage.PackageCopyFileName
                )
            );
        }

        residue.AddRange(
            _extractedArtifactFileNames
                .Where(artifactFileName => File.Exists(Path.Combine(directoryPath, artifactFileName)))
                .Select(artifactFileName => new DmsCleanupResidue(
                    DmsResidueKind.ExtractedArtifact,
                    directoryName + "/" + artifactFileName
                ))
        );

        residue.Add(new DmsCleanupResidue(DmsResidueKind.OperationDirectory, directoryName));
        return residue;
    }

    /// <summary>
    /// D-19: every residue is also a fixed-code log entry, Error for most kinds and Critical for a credential
    /// file; the resource id is a generated name, never the credential's content or a path.
    /// </summary>
    internal static void LogResidue(
        ILogger logger,
        IReadOnlyList<DmsCleanupResidue> residue,
        DmsOperationId operationId
    )
    {
        foreach (DmsCleanupResidue item in residue)
        {
            if (item.Kind == DmsResidueKind.CredentialFile)
            {
                logger.LogCritical(
                    CredentialResidue,
                    "DMS data store provisioning operation {OperationId} could not remove the credential file {ResourceId}; remove it now by the operator residue procedure",
                    operationId.Value,
                    item.ResourceId
                );
                continue;
            }

            logger.LogError(
                ResidueLeft,
                "DMS data store provisioning operation {OperationId} could not remove {ResidueKind} {ResourceId}; remove it by the operator residue procedure",
                operationId.Value,
                item.Kind,
                item.ResourceId
            );
        }
    }

    private string ArtifactDirectory =>
        _options.ArtifactDirectory
        ?? throw new InvalidOperationException(
            "DmsDataStoreProvisioning:ArtifactDirectory is not configured; static validation admits no such state."
        );

    private (string PackageId, string PackageVersion) AllowlistEntryFor(DmsDatabaseTemplate template)
    {
        if (
            _options.Templates is not null
            && _options.Templates.TryGetValue(
                template.WireValue,
                out DmsDataStoreProvisioningOptions.TemplateAllowlistEntry? entry
            )
            && entry is { PackageId: not null, PackageVersion: not null }
        )
        {
            return (entry.PackageId, entry.PackageVersion);
        }

        throw new InvalidOperationException(
            $"DmsDataStoreProvisioning:Templates:{template.WireValue} is not configured; static validation admits no such state."
        );
    }

    /// <summary>The first configuration comparison the manifest fails, by name, or null when it passes every one.</summary>
    private string? FirstConfigurationMismatch(
        RestoreManifest manifest,
        DmsDatabaseTemplate template,
        string packageId
    )
    {
        DmsDataStoreProvisioningOptions.CompatibilityExpectations compatibility = _options.Compatibility
            ?? throw new InvalidOperationException(
                "DmsDataStoreProvisioning:Compatibility is not configured; static validation admits no such state."
            );
        HashSet<string> projects = new(manifest.Projects, StringComparer.OrdinalIgnoreCase);

        // In the order; the first comparison that fails names the refusal.
        (string Check, bool Matches)[] comparisons =
        [
            (nameof(manifest.DatabaseEngine), Same(manifest.DatabaseEngine, _options.Provider)),
            (nameof(manifest.TemplateKind), Same(manifest.TemplateKind, template.TemplateKind)),
            (
                nameof(manifest.DataStandardVersion),
                Same(manifest.DataStandardVersion, compatibility.DataStandardVersion)
                    && packageId.EndsWith("." + manifest.DataStandardVersion, StringComparison.Ordinal)
            ),
            (
                nameof(manifest.EffectiveSchemaHash),
                Same(manifest.EffectiveSchemaHash, compatibility.EffectiveSchemaHash)
            ),
            (nameof(manifest.Projects), projects.SetEquals(compatibility.Projects ?? [])),
            (
                nameof(manifest.ApiSchemaFormatVersion),
                MeetsOptional(manifest.ApiSchemaFormatVersion, compatibility.ApiSchemaFormatVersion)
            ),
            (
                nameof(manifest.RelationalMappingVersion),
                MeetsOptional(manifest.RelationalMappingVersion, compatibility.RelationalMappingVersion)
            ),
            (
                nameof(manifest.DocumentJsonColumnType),
                Same(
                    manifest.DocumentJsonColumnType,
                    RestoreManifest.DocumentJsonColumnTypeFor(manifest.DatabaseEngine)
                )
            ),
        ];
        return Array.Find(comparisons, comparison => !comparison.Matches).Check;
    }

    /// <summary>An optional expectation is met when it is omitted or equal.</summary>
    private static bool MeetsOptional(string actual, string? expected) =>
        string.IsNullOrWhiteSpace(expected) || Same(actual, expected);

    /// <summary>The pin: identity in the allowlist's spelling, hashes and versions from the private copy and its manifest.</summary>
    private static DmsTrustedArtifactPin PinFor(
        StagedTemplatePackage staged,
        string packageId,
        string packageVersion
    ) =>
        new()
        {
            ContractVersion = DmsTrustedArtifactPin.CurrentContractVersion,
            // Equal to the configured provider once the engine comparison has passed.
            Provider = staged.Manifest.DatabaseEngine,
            PackageId = packageId,
            PackageVersion = packageVersion,
            PackageSha256 = staged.PackageSha256,
            ArtifactSha256 = staged.Manifest.ArtifactSha256,
            TemplateKind = staged.Manifest.TemplateKind,
            DataStandardVersion = staged.Manifest.DataStandardVersion,
            EffectiveSchemaHash = staged.Manifest.EffectiveSchemaHash,
            InventorySha256 = staged.Manifest.InventorySha256,
            ApiSchemaFormatVersion = staged.Manifest.ApiSchemaFormatVersion,
            RelationalMappingVersion = staged.Manifest.RelationalMappingVersion,
        };

    private TemplateArtifactStaging.Failure Refused(
        DmsDatabaseTemplate template,
        DmsProvisioningFailure failure,
        DmsCleanupReport? cleanup = null
    )
    {
        _logger.LogWarning(
            ArtifactRefused,
            "DMS template artifact for template {Template} was refused at {Step} with {Code} ({Category}); exception types {ExceptionTypeChain}",
            template.WireValue,
            failure.Diagnostic.Operation,
            failure.Code,
            failure.Category,
            failure.Diagnostic.ExceptionTypeChain.Length == 0 ? "none" : failure.Diagnostic.ExceptionTypeChain
        );
        return new TemplateArtifactStaging.Failure(failure, cleanup ?? DmsCleanupReport.Clean);
    }

    private static DmsProvisioningFailure Failure(
        DmsProvisioningFailureCode code,
        string operation,
        Exception? exception = null
    ) =>
        DmsProvisioningFailure.Create(
            code,
            exception is null
                ? DmsProvisioningDiagnostic.ForOperation(operation)
                : DmsProvisioningDiagnostic.From(exception, operation)
        );

    private static bool Same(string? actual, string? expected) =>
        string.Equals(actual, expected, StringComparison.Ordinal);
}
