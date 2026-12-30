# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Pins eng/ci/package-attestation.psm1, the SBOM generation, the SBOM content check and the
# self-verification that the pack jobs of on-prerelease.yml run before anything is published.

BeforeAll {
    $script:repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
    # No -Force, for the reason package-helpers.psm1 gives.
    Import-Module (Join-Path $script:repoRoot 'eng/ci/package-attestation.psm1') -ErrorAction Stop

    # Stand-ins for the native commands, so Pester can mock them inside the module. They live in the
    # module's own scope: a global dotnet would shadow the real one for every test file that follows.
    & (Get-Module package-attestation) {
        function script:dotnet { $global:LASTEXITCODE = 0 }
        function script:sbom-tool {
            [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseApprovedVerbs', '', Justification = 'Matches the external executable name for mocking.')]
            param()
            $global:LASTEXITCODE = 0
        }
        function script:gh { $global:LASTEXITCODE = 0 }
    }

    function New-Manifest {
        [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Writes only a disposable file in Pester TestDrive.')]
        param([int] $Dependencies, [string] $Path = (Join-Path $TestDrive "$([guid]::NewGuid()).json"))
        $packages = @(@{ SPDXID = 'SPDXRef-RootPackage'; name = 'EdFi.Api.Test' })
        if ($Dependencies -gt 0) { $packages += 1..$Dependencies | ForEach-Object { @{ SPDXID = "SPDXRef-Package-$_"; name = "Dependency.$_" } } }
        @{ spdxVersion = 'SPDX-2.2'; packages = $packages } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Path
        $Path
    }
}

AfterAll {
    & (Get-Module package-attestation) {
        Remove-Item function:dotnet, function:sbom-tool, function:gh -ErrorAction SilentlyContinue
    }
}

Describe 'Assert-SbomContent' {
    It 'returns the counts of a manifest with enough dependencies' {
        $result = Assert-SbomContent -ManifestPath (New-Manifest -Dependencies 12)

        $result.Root | Should -BeExactly 'EdFi.Api.Test'
        $result.Total | Should -Be 13
        $result.Dependencies | Should -Be 12
    }

    It 'accepts a manifest at exactly the minimum' {
        { Assert-SbomContent -ManifestPath (New-Manifest -Dependencies 10) } | Should -Not -Throw
    }

    It 'refuses a manifest that lists only the package itself' {
        { Assert-SbomContent -ManifestPath (New-Manifest -Dependencies 0) } | Should -Throw '*0 dependencies*minimum of 10*'
    }

    It 'refuses a manifest below the minimum it is given' {
        { Assert-SbomContent -ManifestPath (New-Manifest -Dependencies 4) -MinimumDependencies 5 } | Should -Throw '*4 dependencies*minimum of 5*'
    }

    It 'refuses a truncated manifest' {
        $path = Join-Path $TestDrive 'truncated.json'
        '{ "spdxVersion": "SPDX-2.2", "packages": [' | Set-Content -LiteralPath $path

        { Assert-SbomContent -ManifestPath $path } | Should -Throw '*not valid JSON*'
    }

    It 'refuses a manifest without a root package' {
        $path = Join-Path $TestDrive 'no-root.json'
        '{ "packages": [ { "SPDXID": "SPDXRef-Package-1", "name": "a" } ] }' | Set-Content -LiteralPath $path

        { Assert-SbomContent -ManifestPath $path -MinimumDependencies 0 } | Should -Throw '*0 root packages*'
    }

    It 'refuses a missing manifest' {
        { Assert-SbomContent -ManifestPath (Join-Path $TestDrive 'missing.json') } | Should -Throw '*was not found*'
    }
}

Describe 'New-PackageSbom' {
    BeforeEach {
        Push-Location $TestDrive
        $script:package = Join-Path $TestDrive 'EdFi.Api.Test.1.0.0.nupkg'
        'package' | Set-Content -LiteralPath $script:package
        Mock -ModuleName package-attestation dotnet { $global:LASTEXITCODE = 0 }
        Mock -ModuleName package-attestation sbom-tool {
            $global:LASTEXITCODE = 0
            New-Item -ItemType Directory -Force -Path '_manifest/spdx_2.2' | Out-Null
            $packages = @(@{ SPDXID = 'SPDXRef-RootPackage'; name = 'EdFi.Api.Test' })
            $packages += 1..12 | ForEach-Object { @{ SPDXID = "SPDXRef-Package-$_"; name = "Dependency.$_" } }
            @{ packages = $packages } | ConvertTo-Json -Depth 5 | Set-Content '_manifest/spdx_2.2/manifest.spdx.json'
        }
    }

    AfterEach {
        Pop-Location
    }

    It 'generates the SBOM for the package, with the name and version it is given' {
        $result = New-PackageSbom -PackageFile $script:package -PackageName 'EdFi.Api.Test' -Version '1.0.0'

        $result.Dependencies | Should -Be 12
        Should -Invoke -ModuleName package-attestation sbom-tool -Times 1 -Exactly -ParameterFilter {
            $args -contains '-pn' -and $args -contains 'EdFi.Api.Test' -and $args -contains '-pv' -and $args -contains '1.0.0'
        }
        Get-Content -LiteralPath (Join-Path $TestDrive 'buildfilelist.txt') | Should -Contain $script:package
    }

    It 'installs the pinned sbom-tool' {
        New-PackageSbom -PackageFile $script:package -PackageName 'EdFi.Api.Test' -Version '1.0.0' | Out-Null

        Should -Invoke -ModuleName package-attestation dotnet -Times 1 -Exactly -ParameterFilter {
            $args -contains '--version' -and $args -contains '4.1.13'
        }
    }

    It 'fails when the package is missing, before it runs any tool' {
        { New-PackageSbom -PackageFile (Join-Path $TestDrive 'missing.nupkg') -PackageName 'EdFi.Api.Test' -Version '1.0.0' } |
            Should -Throw '*was not found*'

        Should -Invoke -ModuleName package-attestation dotnet -Times 0 -Exactly
        Should -Invoke -ModuleName package-attestation sbom-tool -Times 0 -Exactly
    }

    It 'fails when the tool install fails' {
        Mock -ModuleName package-attestation dotnet { $global:LASTEXITCODE = 1 }

        { New-PackageSbom -PackageFile $script:package -PackageName 'EdFi.Api.Test' -Version '1.0.0' } |
            Should -Throw '*Installing Microsoft.Sbom.DotNetTool failed with exit code 1*'
        Should -Invoke -ModuleName package-attestation sbom-tool -Times 0 -Exactly
    }

    It 'fails when sbom-tool exits non-zero, though pwsh would not stop on it' {
        Mock -ModuleName package-attestation sbom-tool { $global:LASTEXITCODE = 3 }

        { New-PackageSbom -PackageFile $script:package -PackageName 'EdFi.Api.Test' -Version '1.0.0' } |
            Should -Throw '*sbom-tool generate failed with exit code 3*'
    }

    It 'fails when the manifest lists too few dependencies' {
        { New-PackageSbom -PackageFile $script:package -PackageName 'EdFi.Api.Test' -Version '1.0.0' -MinimumDependencies 50 } |
            Should -Throw '*12 dependencies*minimum of 50*'
    }
}

Describe 'Assert-PackageAttestation' {
    BeforeEach {
        $script:calls = [Collections.Generic.List[string]]::new()
        Mock -ModuleName package-attestation Start-Sleep { }
    }

    It 'verifies the provenance, then the SBOM with its predicate type' {
        Mock -ModuleName package-attestation gh { $global:LASTEXITCODE = 0 }

        Assert-PackageAttestation -PackageFile 'EdFi.Api.Test.1.0.0.nupkg' -Repository 'Ed-Fi-Alliance-OSS/Data-Management-Service'

        Should -Invoke -ModuleName package-attestation gh -Times 2 -Exactly
        Should -Invoke -ModuleName package-attestation gh -Times 1 -Exactly -ParameterFilter {
            $args -contains 'verify' -and $args -contains 'Ed-Fi-Alliance-OSS/Data-Management-Service' -and $args -notcontains '--predicate-type'
        }
        Should -Invoke -ModuleName package-attestation gh -Times 1 -Exactly -ParameterFilter {
            $args -contains '--predicate-type' -and $args -contains 'https://spdx.dev/Document/v2.2'
        }
    }

    It 'retries a check that fails while the attestation is indexed' {
        $script:tries = 0
        Mock -ModuleName package-attestation gh {
            $script:tries++
            $global:LASTEXITCODE = if ($script:tries -lt 3) { 1 } else { 0 }
        }

        { Assert-PackageAttestation -PackageFile 'a.nupkg' -Repository 'o/r' } | Should -Not -Throw
        Should -Invoke -ModuleName package-attestation Start-Sleep -Times 2 -Exactly
    }

    It 'fails when a check never verifies, and does not go on to the next' {
        Mock -ModuleName package-attestation gh { $global:LASTEXITCODE = 1 }

        { Assert-PackageAttestation -PackageFile 'a.nupkg' -Repository 'o/r' -Attempts 2 } |
            Should -Throw '*provenance attestation of a.nupkg did not verify after 2 attempts*'
        Should -Invoke -ModuleName package-attestation gh -Times 2 -Exactly
    }
}
