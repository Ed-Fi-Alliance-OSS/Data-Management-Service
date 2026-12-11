# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Shared by the tests that prove a package is promoted by on-release.yml. The one step that promotes
# every package of the release runs here for real, in a child process, against a scratch release
# source, with the two promotions it reaches replaced by fakes that record what each is asked to
# promote and can be told to refuse a package. What a test then reads is what the step promoted
# and at which version, not the text of the step.

# No -Force, for the reason package-helpers.psm1 gives.
Import-Module (Join-Path $PSScriptRoot 'WorkflowText.psm1') -ErrorAction Stop

$script:repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))

function Get-ReleasePromotionStep {
    <#
    .SYNOPSIS
        Returns the one step of the promote job that promotes the packages of the release, found by
        the function it calls rather than by its name.
    .PARAMETER Workflow
        The text of on-release.yml.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)] [string] $Workflow)

    $steps = @(Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $Workflow -Id 'promote-azure-artifact') |
            Where-Object { (Get-WorkflowStepRun -Step $_) -match 'Invoke-ReleasePackagePromotion' })
    if ($steps.Count -ne 1) {
        throw "Expected one step of promote-azure-artifact to call Invoke-ReleasePackagePromotion and found $($steps.Count)."
    }
    return $steps[0]
}

function New-ReleasePromotionSource {
    <#
    .SYNOPSIS
        Writes a scratch release source holding only the files the version functions read, each
        declaring a different version, so a promotion that reads the wrong file gives itself away.
    #>
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Writes only a disposable scratch fixture.')]
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string] $Root,
        [string] $Plugins = '1.1.0',
        [string] $CustomValidation = '1.2.0',
        [string] $Identity = '1.3.0',
        [string] $Secrets = '1.4.0',
        [string] $ToolPatch = '2'
    )

    $files = @{
        'src/plugins/Directory.Build.props'                                                                                           = "<Project><PropertyGroup><VersionPrefix>$Plugins</VersionPrefix></PropertyGroup></Project>"
        'src/dms/core/EdFi.DataManagementService.CustomValidation/EdFi.DataManagementService.CustomValidation.csproj'                 = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><VersionPrefix>$CustomValidation</VersionPrefix></PropertyGroup></Project>"
        'src/dms/core/EdFi.DataManagementService.Identity/EdFi.DataManagementService.Identity.csproj'                                 = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><VersionPrefix>$Identity</VersionPrefix></PropertyGroup></Project>"
        'src/config/contracts/EdFi.DmsConfigurationService.Secrets/EdFi.DmsConfigurationService.Secrets.csproj'                       = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><Version>$Secrets</Version></PropertyGroup></Project>"
        'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/EdFi.DmsConfigurationService.SecurityMetadataTools.csproj' = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><SecurityMetadataToolsPatchVersion>$ToolPatch</SecurityMetadataToolsPatchVersion></PropertyGroup></Project>"
    }
    foreach ($relative in $files.Keys) {
        $path = Join-Path $Root $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
        Set-Content -LiteralPath $path -Value $files[$relative]
    }
}

# Runs in the child process. Both promotions are global aliases, which a call from inside a module
# finds before the module's own function.
$script:driver = @'
param([Parameter(Mandatory)] [string] $StepPath)

$ErrorActionPreference = 'Stop'

function Save-Promotion {
    param($PackagesURL, $Username, $Password, $ServiceIndexUrl, $ApiKey, $PackageName, $Version, $ReleaseVersion, $AttestationCompanion, $Probe, $GetViewVersions, $Promote)

    if ($PackageName -in ($env:PROMOTION_REFUSE -split ';' | Where-Object { $_ })) {
        throw "The feed refused $PackageName."
    }

    $isTemplate = $null -ne $AttestationCompanion
    Add-Content -LiteralPath $env:PROMOTION_CAPTURE -Value ([pscustomobject]@{
            Name            = $PackageName
            Version         = if ($isTemplate) { $ReleaseVersion } else { $Version }
            Promotion       = if ($isTemplate) { 'Template' } else { 'Contract' }
            Companion       = $AttestationCompanion
            Username        = $Username
            ApiKey          = $ApiKey
            Password        = ($Password -is [securestring])
            PackagesURL     = $PackagesURL
            ServiceIndexUrl = $ServiceIndexUrl
        } | ConvertTo-Json -Compress)
}

Set-Alias -Name Invoke-ContractPromotion -Value Save-Promotion -Scope Global
Set-Alias -Name Invoke-TemplatePromotion -Value Save-Promotion -Scope Global

# The failure is printed as its message, so a test reads it without the console's wrapping and colour.
try {
    & { . $StepPath }
}
catch {
    Write-Host "STEP FAILED: $($_.Exception.Message)"
    exit 1
}
'@

function Invoke-ReleasePromotionStep {
    <#
    .SYNOPSIS
        Runs the promotion step of on-release.yml as the runner would and reports what it promoted.
    .DESCRIPTION
        The step runs with the scratch source as its working directory, the copies of the modules it
        imports beside it, and the environment the job gives it. The result has ExitCode and Printed
        for the run, Promoted for each promotion the step asked for in order, and Summary for the
        text the step wrote to the job summary.
    .PARAMETER Workflow
        The text of on-release.yml.
    .PARAMETER SourceRoot
        A scratch release source from New-ReleasePromotionSource, or one a test wrote, to run in.
    .PARAMETER ReleaseRef
        The tag the run is for.
    .PARAMETER Refuse
        Names of packages whose promotion the feed refuses.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [string] $Workflow,
        [Parameter(Mandatory)] [string] $SourceRoot,
        [string] $ReleaseRef = 'v8.1.0',
        [string[]] $Refuse = @()
    )

    foreach ($module in 'package-helpers.psm1', 'eng/verification/ContractPackageComparison.psm1', 'eng/ci/release-manifest.psm1') {
        $target = Join-Path $SourceRoot $module
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item -LiteralPath (Join-Path $script:repoRoot $module) -Destination $target -Force
    }

    $id = [guid]::NewGuid().ToString('N')
    $scratch = Join-Path ([System.IO.Path]::GetTempPath()) "release-promotion-step-$id"
    New-Item -ItemType Directory -Path $scratch | Out-Null
    $capture = Join-Path $scratch 'promoted.jsonl'
    $summary = Join-Path $scratch 'summary.md'
    $stepPath = Join-Path $scratch 'step.ps1'
    $driverPath = Join-Path $scratch 'driver.ps1'
    Set-Content -LiteralPath $capture -Value $null
    Set-Content -LiteralPath $summary -Value $null
    Set-Content -LiteralPath $stepPath -Value (Get-WorkflowStepRun -Step (Get-ReleasePromotionStep -Workflow $Workflow))
    Set-Content -LiteralPath $driverPath -Value $script:driver

    $environment = @{
        RELEASE_REF            = $ReleaseRef
        ARTIFACTS_USERNAME     = 'feed-user'
        ARTIFACTS_API_KEY      = 'feed-key'
        ARTIFACTS_PACKAGES_URL = 'https://packages.invalid'
        ARTIFACTS_FEED_URL     = 'https://feed.invalid/index.json'
        GITHUB_STEP_SUMMARY    = $summary
        PROMOTION_CAPTURE      = $capture
        PROMOTION_REFUSE       = $Refuse -join ';'
    }
    $saved = @{}
    foreach ($name in $environment.Keys) {
        $saved[$name] = [System.Environment]::GetEnvironmentVariable($name)
        [System.Environment]::SetEnvironmentVariable($name, $environment[$name])
    }
    Push-Location -LiteralPath $SourceRoot
    try {
        # pwsh, not this process's own executable: on a host where pwsh is a dotnet global tool the
        # current process is dotnet.
        $printed = & pwsh -NoProfile -NonInteractive -File $driverPath -StepPath $stepPath 2>&1 | ForEach-Object { "$_" }
        $exitCode = $LASTEXITCODE
        [pscustomobject]@{
            ExitCode = $exitCode
            Printed  = ($printed -join "`n")
            Promoted = @(Get-Content -LiteralPath $capture | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json })
            Summary  = (Get-Content -LiteralPath $summary -Raw)
        }
    }
    finally {
        Pop-Location
        foreach ($name in $saved.Keys) {
            [System.Environment]::SetEnvironmentVariable($name, $saved[$name])
        }
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Export-ModuleMember -Function Get-ReleasePromotionStep, New-ReleasePromotionSource, Invoke-ReleasePromotionStep
