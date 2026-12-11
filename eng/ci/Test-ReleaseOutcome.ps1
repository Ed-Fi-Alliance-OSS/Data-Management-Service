# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

<#
    .SYNOPSIS
        Checks that a release was promoted: its images and packages are where the flip puts them.
    .DESCRIPTION
        After a pre-release is flipped to a full release, the promotion copies the pre-release
        images to the release tags and moves the packages to the feed's Release view. This script
        checks the result, from the release manifest:

        Image:  the image X.Y.Z, and X.Y while this is the newest full release of its line,
                resolve to the digest of the pre-release image dms-pre-X.Y.Z or cs-pre-X.Y.Z
                they were promoted from. When a newer full release is published on the line, X.Y
                belongs to it: its row passes, names that release and reads nothing.
        Feed:   every package, and each attestation companion the manifest requires, is in the
                feed's Release view at its expected version. A package whose publication is held
                under RepositoryVariables is expected too, exactly as Test-ReleaseReadiness.ps1
                expects it; its failed rows name the hold.

        The script prints one line per check, opening with PASS or FAIL, appends a markdown
        checklist to GITHUB_STEP_SUMMARY when that is set, and exits 1 when any check failed. It
        reads release facts, such as the version each contract declares, from SourceRoot.
    .PARAMETER Tag
        The release tag, for example v8.1.0.
    .PARAMETER SourceRoot
        The root of the source tree at the tag.
    .PARAMETER ServiceIndexUrl
        The feed's NuGet v3 service index. The feed is read anonymously. Default: Invoke-ReleaseOutcome's.
    .PARAMETER DmsImage
        The DMS image repository. Default: the release manifest's.
    .PARAMETER RepositoryVariables
        Repository variable names and values. A package whose publication hold lists a variable
        that is not 'true' here, in any case, is held, and its failed rows say so.
    .PARAMETER InspectImage
        Seam for tests: param($Reference) returns an image's top-level digest or $null.
    .PARAMETER TestPackageInView
        Seam for tests: param($PackageName, $Version) returns whether the Release view has the version.
    .PARAMETER GetPackageVersion
        Seam for tests: param($Package, $ReleaseVersion) returns the package's expected version.
    .PARAMETER GetReleasedVersion
        Seam for tests: returns the versions of every published full release, without the v. Default: the
        GitHub Releases of the repository this runs in.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]
    $Tag,

    [Parameter(Mandatory)]
    [string]
    $SourceRoot,

    [string]
    $ServiceIndexUrl,

    [string]
    $DmsImage,

    [hashtable]
    $RepositoryVariables = @{},

    [scriptblock]
    $InspectImage,

    [scriptblock]
    $TestPackageInView,

    [scriptblock]
    $GetPackageVersion,

    [scriptblock]
    $GetReleasedVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# No -Force, for the reason package-helpers.psm1 gives.
Import-Module (Join-Path $PSScriptRoot 'release-classification.psm1')
Import-Module (Join-Path $PSScriptRoot 'release-readiness.psm1')

Assert-ReleaseRef -ReleaseRef $Tag -Prefix v

# Only the settings and seams the caller supplied are passed, so each default stays where it is
# defined, as in Test-ReleaseReadiness.ps1.
$optional = @{}
foreach ($name in 'ServiceIndexUrl', 'DmsImage', 'InspectImage', 'TestPackageInView', 'GetPackageVersion', 'GetReleasedVersion') {
    if ($PSBoundParameters.ContainsKey($name)) { $optional[$name] = $PSBoundParameters[$name] }
}

# One line per row, opening with its verdict, so no value from a registry or the feed ever starts a
# line of the log, and printed as each row comes, as in Test-ReleaseReadiness.ps1.
$rows = [System.Collections.Generic.List[object]]::new()
Invoke-ReleaseOutcome -Tag $Tag -SourceRoot $SourceRoot -RepositoryVariables $RepositoryVariables @optional | ForEach-Object {
    $rows.Add($_)
    Write-Output ('{0} {1} {2}: expected {3}; actual {4}' -f $(if ($_.Passed) { 'PASS' } else { 'FAIL' }), $_.Category, $_.Item, $_.Expected, $_.Actual)
}

if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
    ConvertTo-ReadinessChecklist -Row $rows -Tag $Tag -Title 'Release outcome' | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}

$failed = @($rows | Where-Object { -not $_.Passed })
if ($failed.Count -gt 0) {
    Write-Output "$($failed.Count) of $($rows.Count) outcome checks failed."
    exit 1
}

Write-Output "All $($rows.Count) outcome checks passed."
exit 0
