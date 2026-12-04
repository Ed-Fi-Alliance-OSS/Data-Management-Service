# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
    .SYNOPSIS
        Checks that a pre-release is ready to be flipped to a full release.
    .DESCRIPTION
        Publishing GitHub Release vX.Y.Z as a pre-release creates the tag and starts the builder
        runs. Before a human flips it to a full release, which promotes the packages and images,
        this script checks, from the release manifest:

        Release:  the GitHub Release is still a pre-release.
        Builder:  the latest run of each builder workflow for the tag's commit concluded success.
        Image:    the pre-release images dms-pre-X.Y.Z, dms-pre-X.Y, cs-pre-X.Y.Z and cs-pre-X.Y
                  resolve, and each X.Y digest equals its X.Y.Z digest.
        Asset:    every release asset the manifest lists is attached to the GitHub Release and
                  uploaded. An attached asset the manifest does not list is a warning row, not a
                  failure.
        Feed:     every package, and each attestation companion the manifest requires, is in the
                  feed's Local view at its expected version. A package whose publication is held
                  under RepositoryVariables is expected too, as the flip promotes it anyway; its
                  failed rows name the hold.

        The script prints one line per check, opening with PASS or FAIL, appends a markdown
        checklist to GITHUB_STEP_SUMMARY when that is set, and exits 1 when any check failed. It
        reads release facts, such as the version each contract declares, from SourceRoot. In the
        Verify Release Readiness workflow the script and SourceRoot are the same tree, the tag's.
        A run from another checkout with a SourceRoot of a tag's tree judges it by this checkout's
        rules.
    .PARAMETER Tag
        The release tag, for example v8.1.0.
    .PARAMETER Commit
        The full SHA of the commit the release tag points at.
    .PARAMETER SourceRoot
        The root of the source tree at the tag.
    .PARAMETER Repository
        The GitHub repository that owns the release. Default: Invoke-ReleaseReadiness's.
    .PARAMETER ServiceIndexUrl
        The feed's NuGet v3 service index. The feed is read anonymously. Default: Invoke-ReleaseReadiness's.
    .PARAMETER DmsImage
        The DMS image repository. Default: the release manifest's.
    .PARAMETER RepositoryVariables
        Repository variable names and values. A package whose publication hold lists a variable
        that is not 'true' here, in any case, is held, and its failed rows say so.
    .PARAMETER InvokeGitHubApi
        Seam for tests: param($Path) returns the parsed GitHub REST response.
    .PARAMETER InspectImage
        Seam for tests: param($Reference) returns an image's top-level digest or $null.
    .PARAMETER TestPackageInView
        Seam for tests: param($PackageName, $Version) returns whether the Local view has the version.
    .PARAMETER GetPackageVersion
        Seam for tests: param($Package, $ReleaseVersion) returns the package's expected version.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]
    $Tag,

    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string]
    $Commit,

    [Parameter(Mandatory)]
    [string]
    $SourceRoot,

    [string]
    $Repository,

    [string]
    $ServiceIndexUrl,

    [string]
    $DmsImage,

    [hashtable]
    $RepositoryVariables = @{},

    [scriptblock]
    $InvokeGitHubApi,

    [scriptblock]
    $InspectImage,

    [scriptblock]
    $TestPackageInView,

    [scriptblock]
    $GetPackageVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# No -Force, for the reason package-helpers.psm1 gives.
Import-Module (Join-Path $PSScriptRoot 'release-classification.psm1')
Import-Module (Join-Path $PSScriptRoot 'release-readiness.psm1')

Assert-ReleaseRef -ReleaseRef $Tag -Prefix v

# Only the settings and seams the caller supplied are passed, so each default stays where it is
# defined: the repository and feed in release-readiness.psm1, the image in release-manifest.psm1,
# and each seam's real call.
$optional = @{}
foreach ($name in 'Repository', 'ServiceIndexUrl', 'DmsImage', 'InvokeGitHubApi', 'InspectImage', 'TestPackageInView', 'GetPackageVersion') {
    if ($PSBoundParameters.ContainsKey($name)) { $optional[$name] = $PSBoundParameters[$name] }
}

# One line per row, opening with its verdict, so no value from an API ever starts a line of the log.
# Each is printed as the check emits it, so a later check that stalls leaves the earlier results in
# the log; every row is kept for the summary and the exit code.
$rows = [System.Collections.Generic.List[object]]::new()
Invoke-ReleaseReadiness -Tag $Tag -Commit $Commit -SourceRoot $SourceRoot -RepositoryVariables $RepositoryVariables @optional | ForEach-Object {
    $rows.Add($_)
    Write-Output ('{0} {1} {2}: expected {3}; actual {4}' -f $(if ($_.Passed) { 'PASS' } else { 'FAIL' }), $_.Category, $_.Item, $_.Expected, $_.Actual)
}

if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
    ConvertTo-ReadinessChecklist -Row $rows -Tag $Tag | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}

$failed = @($rows | Where-Object { -not $_.Passed })
if ($failed.Count -gt 0) {
    Write-Output "$($failed.Count) of $($rows.Count) readiness checks failed."
    exit 1
}

Write-Output "All $($rows.Count) readiness checks passed."
exit 0
