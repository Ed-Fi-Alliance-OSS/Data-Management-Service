# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# The SBOM and attestation steps that run inside a pack job of on-prerelease.yml. The SBOM is made
# next to the build output, where sbom-tool can read obj/project.assets.json; made from the nupkg
# alone, as the earlier separate jobs did, it listed only the package itself. A green sbom-tool run
# does not prove a usable SBOM, so the manifest is checked before it is attested.

$ErrorActionPreference = 'Stop'

# The SPDX version sbom-tool writes decides the predicate type actions/attest stores for the SBOM.
$script:SbomPredicateType = 'https://spdx.dev/Document/v2.2'
$script:SbomToolVersion = '4.1.13'

function Assert-SbomContent {
    <#
    .SYNOPSIS
        Throws unless an SPDX manifest is valid JSON and lists enough packages besides the root one.
    .DESCRIPTION
        sbom-tool still writes a valid manifest when it finds no dependencies, with only the package
        itself in it, and a run that stops part way leaves a truncated file. Neither fails the
        generate step, so the manifest is read here before anything attests it.
    .PARAMETER ManifestPath
        The manifest.spdx.json that sbom-tool wrote.
    .PARAMETER MinimumDependencies
        The fewest packages the manifest may list besides the root package.
    .OUTPUTS
        An object with the Root package name, the Total package count and the Dependencies count.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]
        [string]
        $ManifestPath,

        [ValidateRange(0, 100000)]
        [int]
        $MinimumDependencies = 10
    )

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "The SBOM manifest was not found: $ManifestPath"
    }
    try {
        $manifest = Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "The SBOM manifest is not valid JSON: $ManifestPath. $($_.Exception.Message)"
    }

    $packages = @($manifest.packages)
    $root = @($packages | Where-Object { $_.SPDXID -ceq 'SPDXRef-RootPackage' })
    if ($root.Count -ne 1) {
        throw "The SBOM manifest lists $($root.Count) root packages; it must list exactly one."
    }
    $dependencies = $packages.Count - 1
    if ($dependencies -lt $MinimumDependencies) {
        throw "The SBOM lists $dependencies dependencies, fewer than the minimum of $MinimumDependencies. Was sbom-tool run without the build output?"
    }

    [pscustomobject]@{
        Root = [string] $root[0].name
        Total = $packages.Count
        Dependencies = $dependencies
    }
}

function New-PackageSbom {
    <#
    .SYNOPSIS
        Generates the SPDX 2.2 SBOM for a packed nupkg and checks it, from the build's working directory.
    .DESCRIPTION
        Installs the pinned sbom-tool, generates the manifest under ./_manifest/spdx_2.2, fails on a
        non-zero sbom-tool exit code, which pwsh would otherwise swallow, and runs Assert-SbomContent.
    .PARAMETER PackageFile
        The nupkg the SBOM describes.
    .PARAMETER PackageName
        The package id, written to the SBOM as the product name.
    .PARAMETER Version
        The package version, written to the SBOM as the product version.
    .PARAMETER BuildComponentPath
        Where sbom-tool looks for the build's package assets.
    .PARAMETER MinimumDependencies
        Passed to Assert-SbomContent.
    #>
    [CmdletBinding(SupportsShouldProcess = $true)]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]
        [string]
        $PackageFile,

        [Parameter(Mandatory)]
        [string]
        $PackageName,

        [Parameter(Mandatory)]
        [string]
        $Version,

        [string]
        $BuildComponentPath = './',

        [int]
        $MinimumDependencies = 10
    )

    if (-not (Test-Path -LiteralPath $PackageFile -PathType Leaf)) {
        throw "Expected package was not found: $PackageFile"
    }
    if (-not $PSCmdlet.ShouldProcess($PackageFile, 'Generate the SBOM')) {
        return
    }

    (Resolve-Path -LiteralPath $PackageFile).Path > buildfilelist.txt

    dotnet tool install --global Microsoft.Sbom.DotNetTool --version $script:SbomToolVersion
    if ($LASTEXITCODE -ne 0) {
        throw "Installing Microsoft.Sbom.DotNetTool failed with exit code $LASTEXITCODE."
    }

    sbom-tool generate `
        -b ./ `
        -bl ./buildfilelist.txt `
        -bc $BuildComponentPath `
        -pn $PackageName `
        -pv $Version `
        -nsb https://ed-fi.org `
        -m ./ `
        -ps 'Ed-Fi Alliance'
    if ($LASTEXITCODE -ne 0) {
        throw "sbom-tool generate failed with exit code $LASTEXITCODE."
    }

    $result = Assert-SbomContent -ManifestPath '_manifest/spdx_2.2/manifest.spdx.json' -MinimumDependencies $MinimumDependencies
    Write-Information "SBOM: $($result.Total) packages, $($result.Dependencies) dependencies (root: $($result.Root))" -InformationAction Continue
    $result
}

function Assert-PackageAttestation {
    <#
    .SYNOPSIS
        Verifies a package's provenance and SBOM attestations with gh, before anything is published.
    .DESCRIPTION
        The attestations API can take a few seconds to index a new attestation, so each check is
        retried. gh prints no summary without a terminal, so a success is written out here.
    .PARAMETER PackageFile
        The nupkg both attestations name as their subject.
    .PARAMETER Repository
        The repository as owner/name that must have signed them.
    .PARAMETER Attempts
        How many times each check is tried.
    .PARAMETER DelaySeconds
        The wait between two tries.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]
        $PackageFile,

        [Parameter(Mandatory)]
        [string]
        $Repository,

        [ValidateRange(1, 10)]
        [int]
        $Attempts = 3,

        [ValidateRange(0, 120)]
        [int]
        $DelaySeconds = 10
    )

    $checks = @(
        @{ Name = 'provenance'; Arguments = @() }
        @{ Name = 'SBOM'; Arguments = @('--predicate-type', $script:SbomPredicateType) }
    )
    foreach ($check in $checks) {
        $verified = $false
        $extraArguments = $check.Arguments
        for ($attempt = 1; $attempt -le $Attempts -and -not $verified; $attempt++) {
            gh attestation verify $PackageFile -R $Repository @extraArguments
            if ($LASTEXITCODE -eq 0) {
                $verified = $true
            }
            elseif ($attempt -lt $Attempts) {
                Start-Sleep -Seconds $DelaySeconds
            }
        }
        if (-not $verified) {
            throw "The $($check.Name) attestation of $PackageFile did not verify after $Attempts attempts."
        }
        Write-Information "Verified the $($check.Name) attestation of $PackageFile." -InformationAction Continue
    }
}

Export-ModuleMember -Function Assert-SbomContent, New-PackageSbom, Assert-PackageAttestation
