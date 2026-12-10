# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# The one description of what a DMS release produces: the packages, the images, the builder
# workflows and the release assets. A release is two-stage. Publishing GitHub Release vX.Y.Z as a
# pre-release creates the tag and starts the builders, and flipping it to a full release promotes
# the packages and images. Nothing else states what a release is made of, so any count written
# elsewhere drifts as packages are added. Every check that needs the set reads it from here.
#
# This module holds data and the derivation of each package's expected version from the release
# source, plus Invoke-ReleasePackagePromotion, the release's one promotion function, which writes to
# the feed. Nothing else here calls a network service, and nothing reads a repository variable: a
# caller that needs to know whether a package is on hold, or whether a builder ran, answers that
# itself.

$ErrorActionPreference = 'Stop'

# No -Force, for the reason package-helpers.psm1 gives.
Import-Module (Join-Path $PSScriptRoot '../../package-helpers.psm1')

# Repository variables that hold the first publication of the SQL Server templates. Both must be
# 'true' before a tag push publishes them and attaches their SBOM and provenance assets.
$script:MssqlTemplateHold = @('MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED', 'TEMPLATE_ATTESTATION_SIGNING_ENABLED')

# Where each package's own version is declared, relative to the root of the release source. These
# are the paths the release promotion steps read, so the manifest derives the version the release
# promotes.
$script:VersionSources = @{
    'EdFi.Api.SecurityMetadataTools' = 'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/EdFi.DmsConfigurationService.SecurityMetadataTools.csproj'
    'EdFi.Api.Plugins'               = 'src/plugins/Directory.Build.props'
    'EdFi.Api.CustomValidation'      = 'src/dms/core/EdFi.DataManagementService.CustomValidation/EdFi.DataManagementService.CustomValidation.csproj'
    'EdFi.Api.Identity'              = 'src/dms/core/EdFi.DataManagementService.Identity/EdFi.DataManagementService.Identity.csproj'
    'EdFi.Api.Secrets'               = 'src/config/contracts/EdFi.DmsConfigurationService.Secrets/EdFi.DmsConfigurationService.Secrets.csproj'
}

function Get-PackageEntry {
    # One package of the release. Every entry carries the same properties so a caller never has to
    # test for one: a package without an SBOM or a hold carries $null or an empty value.
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [ValidateSet('ReleaseVersion', 'SecurityMetadataTools', 'Contract', 'Template', 'Sdk')] [string] $Kind,
        [Parameter(Mandatory)] [string] $Producer,
        [string] $Sbom,
        [string] $Provenance,
        [string] $DataStandardVersion,
        [ValidateSet('None', 'Optional', 'Required')] [string] $AttestationCompanion = 'None',
        [string[]] $PublicationHold = @()
    )

    [pscustomobject][ordered]@{
        Name                 = $Name
        Kind                 = $Kind
        Producer             = $Producer
        Sbom                 = if ($Sbom) { $Sbom } else { $null }
        Provenance           = if ($Provenance) { $Provenance } else { $null }
        DataStandardVersion  = if ($DataStandardVersion) { $DataStandardVersion } else { $null }
        AttestationCompanion = $AttestationCompanion
        PublicationHold      = [string[]] @($PublicationHold | Where-Object { $_ })
    }
}

function Get-ReleaseManifest {
    <#
    .SYNOPSIS
        Returns the description of what a release produces.
    .DESCRIPTION
        The result has four properties.

        Packages: every NuGet package of the release. Each has Name; Kind (ReleaseVersion,
        SecurityMetadataTools, Contract, Template or Sdk); Producer, the workflow file that builds
        and publishes it; Sbom and Provenance, the names of its release assets, or $null when it
        has none; DataStandardVersion; AttestationCompanion (None, Optional or Required, whether
        an .Attestation companion package at the same version may or must accompany it, Required
        meaning its promotion refuses to run without one); and PublicationHold, the names of the
        repository variables that must all be 'true' before the package is first published, empty
        for a package that is never held.

        Images: the container images. Each has Name, Repository and PrereleasePrefix, the tag
        prefix of the pre-release image that promotion retags.

        Builders: the ten workflow runs that build a release. Each has Workflow, the workflow
        file, Event, and RefFormat, the ref the run is for, with {0} standing for the release
        version, so a caller can find "the run of workflow W for ref R".

        ExtraAssets: release assets that belong to no package.

        The asset names are those of the v8.1.0 release with every publication switch on. The
        entries are created afresh on every call, so a caller cannot change another caller's copy.
    .PARAMETER DmsImageRepository
        The repository of the DMS image. on-release.yml reads it from vars.IMAGE_NAME, so a caller
        that runs under a different name passes it here.
    .EXAMPLE
        (Get-ReleaseManifest).Packages | Where-Object Kind -eq 'Contract'
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [ValidateNotNullOrEmpty()]
        [string]
        $DmsImageRepository = 'edfialliance/ed-fi-api'
    )

    $packages = [System.Collections.Generic.List[object]]::new()

    # Built by on-prerelease.yml: the DMS packages for the dms-pre- release, the Configuration
    # Service packages for the cs-pre- release. Each attaches its SBOM and provenance to the v
    # release.
    $appPackages = @(
        @{ Name = 'EdFi.Api'; Provenance = 'edfiApi.intoto.jsonl'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.ConfigurationService'; Provenance = 'edfiApiConfig.intoto.jsonl'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.SchemaTools'; Provenance = 'edfiApiSchemaTools.intoto.jsonl'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.DocumentCacheAdmin'; Provenance = 'edfiApiDocumentCacheAdmin.intoto.jsonl'; Kind = 'ReleaseVersion' }
        # Packed by the on-prerelease.yml cs-pre- run. The stable-dispatch Pkg workflow for this
        # package is not part of a release.
        @{ Name = 'EdFi.Api.SecurityMetadataTools'; Provenance = 'edfiApiSecurityMetadataTools.intoto.jsonl'; Kind = 'SecurityMetadataTools' }
    )
    foreach ($app in $appPackages) {
        $packages.Add((Get-PackageEntry -Name $app.Name -Kind $app.Kind -Producer 'on-prerelease.yml' `
                -Sbom "$($app.Name)-SBOM.zip" -Provenance $app.Provenance))
    }

    # Contracts are versioned on their own surface and carry no release assets here.
    foreach ($contract in 'EdFi.Api.Plugins', 'EdFi.Api.CustomValidation', 'EdFi.Api.Identity', 'EdFi.Api.Secrets') {
        $packages.Add((Get-PackageEntry -Name $contract -Kind Contract -Producer 'on-prerelease.yml'))
    }

    # Built by the Pkg workflows on the push of the v tag, one package per Data Standard version.
    $sdks = @(
        @{ Workflow = 'Pkg EdFi.Api.Sdk.yml'; Base = 'EdFi.Api.Sdk'; Provenance = @{ '5.2.0' = 'core.sdk.intoto.jsonl'; '6.1.0' = 'core.sdk.6.1.0.intoto.jsonl' } }
        @{ Workflow = 'Pkg EdFi.Api.TestSdk.yml'; Base = 'EdFi.Api.TestSdk'; Provenance = @{ '5.2.0' = 'test.sdk.intoto.jsonl'; '6.1.0' = 'test.sdk.6.1.0.intoto.jsonl' } }
    )
    foreach ($sdk in $sdks) {
        foreach ($standard in '5.2.0', '6.1.0') {
            $name = "$($sdk.Base).Standard.$standard"
            $packages.Add((Get-PackageEntry -Name $name -Kind Sdk -Producer $sdk.Workflow `
                    -Sbom "$name-SBOM.zip" -Provenance $sdk.Provenance[$standard] -DataStandardVersion $standard))
        }
    }

    # PostgreSQL templates may promote without an attestation companion; SQL Server templates may
    # not, and are held until both publication variables are 'true'.
    $templates = @(
        @{ Workflow = 'EdFi.Api.Minimal.Template.PostgreSQL.yml'; Base = 'EdFi.Api.Minimal.Template.PostgreSql'; Mssql = $false; Provenance = @{ '5.2.0' = 'minimal.template.intoto.jsonl'; '6.1.0' = 'minimal.template.6.1.0.intoto.jsonl' } }
        @{ Workflow = 'EdFi.Api.Minimal.Template.MsSql.yml'; Base = 'EdFi.Api.Minimal.Template.MsSql'; Mssql = $true; Provenance = @{ '5.2.0' = 'minimal.template.mssql.intoto.jsonl'; '6.1.0' = 'minimal.template.mssql.6.1.0.intoto.jsonl' } }
        @{ Workflow = 'EdFi.Api.Populated.Template.PostgreSQL.yml'; Base = 'EdFi.Api.Populated.Template.PostgreSql'; Mssql = $false; Provenance = @{ '5.2.0' = 'populated.template.intoto.jsonl'; '6.1.0' = 'populated.template.6.1.0.intoto.jsonl' } }
        @{ Workflow = 'EdFi.Api.Populated.Template.MsSql.yml'; Base = 'EdFi.Api.Populated.Template.MsSql'; Mssql = $true; Provenance = @{ '5.2.0' = 'populated.template.mssql.intoto.jsonl'; '6.1.0' = 'populated.template.mssql.6.1.0.intoto.jsonl' } }
    )
    foreach ($template in $templates) {
        $isMssql = $template.Mssql
        foreach ($standard in '5.2.0', '6.1.0') {
            $name = "$($template.Base).$standard"
            $packages.Add((Get-PackageEntry -Name $name -Kind Template -Producer $template.Workflow `
                    -Sbom "$name-SBOM.zip" -Provenance $template.Provenance[$standard] -DataStandardVersion $standard `
                    -AttestationCompanion $(if ($isMssql) { 'Required' } else { 'Optional' }) `
                    -PublicationHold $(if ($isMssql) { $script:MssqlTemplateHold } else { @() })))
        }
    }

    $images = @(
        [pscustomobject][ordered]@{ Name = 'Dms'; Repository = $DmsImageRepository; PrereleasePrefix = 'dms-pre-' }
        [pscustomobject][ordered]@{ Name = 'ConfigurationService'; Repository = 'edfialliance/ed-fi-api-configuration-service'; PrereleasePrefix = 'cs-pre-' }
    )

    # The merge-or-tag workflows and the six Pkg workflows run on the push of the v tag.
    # on-prerelease.yml runs on the release event of each of the two pre-releases.
    $builders = @(
        foreach ($workflow in @(
                'on-dms-merge-or-tag.yml'
                'on-config-merge-or-tag.yml'
                'Pkg EdFi.Api.Sdk.yml'
                'Pkg EdFi.Api.TestSdk.yml'
                'EdFi.Api.Minimal.Template.PostgreSQL.yml'
                'EdFi.Api.Minimal.Template.MsSql.yml'
                'EdFi.Api.Populated.Template.PostgreSQL.yml'
                'EdFi.Api.Populated.Template.MsSql.yml'
            )) {
            [pscustomobject][ordered]@{ Workflow = $workflow; Event = 'push'; RefFormat = 'v{0}' }
        }
        [pscustomobject][ordered]@{ Workflow = 'on-prerelease.yml'; Event = 'release'; RefFormat = 'dms-pre-{0}' }
        [pscustomobject][ordered]@{ Workflow = 'on-prerelease.yml'; Event = 'release'; RefFormat = 'cs-pre-{0}' }
    )

    [pscustomobject][ordered]@{
        Packages    = $packages.ToArray()
        Images      = $images
        Builders    = $builders
        ExtraAssets = [string[]] @('host-assembly-manifest.md')
    }
}

function Get-ReleasePackageVersion {
    <#
    .SYNOPSIS
        Returns the version a package of a release is expected to have, derived from the release
        source.
    .DESCRIPTION
        ReleaseVersion, Template and Sdk packages carry the release version. The Security Metadata
        Tools package carries it adjusted by the patch version its project commits. A contract
        carries the version its own project or props file declares, which deliberately does not
        move with the release. The files are read from the tree at SourceRoot, at the paths the
        release promotion steps read.
    .PARAMETER Package
        A package entry from Get-ReleaseManifest.
    .PARAMETER ReleaseVersion
        The release version as a semantic version, without the v prefix, for example 8.1.0.
    .PARAMETER SourceRoot
        The root of the release source tree.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [object]
        $Package,

        [Parameter(Mandatory)]
        [string]
        $ReleaseVersion,

        [Parameter(Mandatory)]
        [string]
        $SourceRoot
    )

    $parsed = $null
    if (-not [System.Management.Automation.SemanticVersion]::TryParse($ReleaseVersion, [ref] $parsed) -or $parsed.ToString() -cne $ReleaseVersion) {
        throw "Cannot derive the version of $($Package.Name): ReleaseVersion '$ReleaseVersion' must be a semantic version without a v prefix."
    }

    if ($Package.Kind -in 'ReleaseVersion', 'Template', 'Sdk') {
        return $ReleaseVersion
    }

    if ($Package.Kind -notin 'SecurityMetadataTools', 'Contract' -or -not $script:VersionSources.ContainsKey($Package.Name)) {
        throw "Cannot derive the version of $($Package.Name): no version source is known for kind '$($Package.Kind)'."
    }

    $path = Join-Path $SourceRoot $script:VersionSources[$Package.Name]
    switch ($Package.Name) {
        'EdFi.Api.SecurityMetadataTools' { return Get-SecurityMetadataToolsVersion -AppVersion $ReleaseVersion -StableRelease -ProjectPath $path }
        'EdFi.Api.Plugins' { return Get-PluginsContractVersion -PropsPath $path }
        'EdFi.Api.CustomValidation' { return Get-CustomValidationContractVersion -ProjectPath $path }
        'EdFi.Api.Identity' { return Get-IdentityContractVersion -ProjectPath $path }
        'EdFi.Api.Secrets' { return Get-SecretsContractVersion -ProjectPath $path }
    }
}

function Invoke-ReleasePackagePromotion {
    <#
    .SYNOPSIS
        Promotes one package of a release into the release view, by the kind of the package.
    .DESCRIPTION
        A Template is promoted with its attestation companion, by the rule its manifest entry
        carries. Every other package is promoted by Invoke-ContractPromotion at the version
        Get-ReleasePackageVersion derives: the release version for ReleaseVersion and Sdk packages,
        and a version that does not move with the release for the Security Metadata Tools package
        and the contracts. That promotion leaves a version already in the release view alone and
        refuses one that is on no view, so a rerun after a partial promotion promotes only the rest.
    .PARAMETER Package
        A package entry from Get-ReleaseManifest.
    .PARAMETER ReleaseVersion
        The release version as a semantic version, without the v prefix, for example 8.1.0.
    .PARAMETER SourceRoot
        The root of the release source tree.
    .PARAMETER PackagesURL
        The feed's NuGet Packages API URL.
    .PARAMETER ServiceIndexUrl
        The feed's unscoped NuGet v3 service index, which a contract promotion scopes to each view.
    .PARAMETER Probe
        Asks the feed whether a package version exists, for a template's companion. Injectable.
    .PARAMETER GetViewVersions
        Lists the versions of a package in a view, for a contract. Injectable.
    .PARAMETER Promote
        Performs one promotion. Receives the arguments for Invoke-Promote. Injectable.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Passed through to the promotion functions in splats the rule does not follow.')]
    [CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [object]
        $Package,

        [Parameter(Mandatory)]
        [string]
        $ReleaseVersion,

        [Parameter(Mandatory)]
        [string]
        $SourceRoot,

        [Parameter(Mandatory)]
        [string]
        $PackagesURL,

        [Parameter(Mandatory)]
        [string]
        $ServiceIndexUrl,

        [Parameter(Mandatory)]
        [string]
        $Username,

        [Parameter(Mandatory)]
        [securestring]
        $Password,

        [string]
        $ApiKey = '',

        [scriptblock]
        $Probe,

        [scriptblock]
        $GetViewVersions,

        [scriptblock]
        $Promote
    )

    # Derived first for every kind, so a malformed release version fails before anything is promoted.
    $version = Get-ReleasePackageVersion -Package $Package -ReleaseVersion $ReleaseVersion -SourceRoot $SourceRoot

    $promotion = @{
        PackagesURL = $PackagesURL
        Username    = $Username
        Password    = $Password
        PackageName = $Package.Name
    }
    if ($null -ne $Promote) { $promotion.Promote = $Promote }

    # Asked here, not left to the promotion: both promotions live in package-helpers.psm1, and a
    # -WhatIf given to this function does not reach a function in another module.
    if (-not $PSCmdlet.ShouldProcess("$($Package.Name) $version", 'Promote to the release view')) {
        return
    }

    switch ($Package.Kind) {
        'Template' {
            if ($null -ne $Probe) { $promotion.Probe = $Probe }

            Invoke-TemplatePromotion @promotion -ReleaseVersion $ReleaseVersion -AttestationCompanion $Package.AttestationCompanion
        }
        { $_ -in 'ReleaseVersion', 'Sdk', 'SecurityMetadataTools', 'Contract' } {
            if ($null -ne $GetViewVersions) { $promotion.GetViewVersions = $GetViewVersions }

            Invoke-ContractPromotion @promotion -ServiceIndexUrl $ServiceIndexUrl -ApiKey $ApiKey -Version $version
        }
        default {
            throw "Cannot promote $($Package.Name): no promotion is known for kind '$($Package.Kind)'."
        }
    }
}

Export-ModuleMember -Function Get-ReleaseManifest, Get-ReleasePackageVersion, Invoke-ReleasePackagePromotion
