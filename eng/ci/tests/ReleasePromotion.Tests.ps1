# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Promotion of one package of a release. A template promotes alone: DMS does not sign template
# packages, so no companion package is probed for or promoted. The dispatcher chooses the
# promotion by the manifest kind of the package and gives it the version the release promotes.
# Every package but a template goes through the checked promotion, so a version already in the
# release view is left alone and a version on no view fails.
#
# Every case runs against an injected lookup and promotion, so nothing here reaches a feed
# or needs a credential.

BeforeAll {
    # No -Force, for the reason package-helpers.psm1 gives.
    Import-Module (Join-Path $PSScriptRoot '../../../package-helpers.psm1')
    Import-Module (Join-Path $PSScriptRoot '../release-manifest.psm1')

    $script:packagesUrl = 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_apis/packaging/feeds/EdFi'
    $script:serviceIndexUrl = 'https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json'
    $script:templateName = 'EdFi.Api.Minimal.Template.PostgreSql.6.1.0'

    function Get-FakePassword {
        [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingConvertToSecureStringWithPlainText', '', Justification = 'A literal placeholder for an injected promotion that performs no request.')]
        [CmdletBinding()]
        [OutputType([securestring])]
        param()

        return ConvertTo-SecureString -String 'not-a-real-token' -AsPlainText -Force
    }

    $script:password = Get-FakePassword

    # A promotion that records what it was asked to do, in order.
    function Get-PromotionRecorder {
        [CmdletBinding()]
        [OutputType([hashtable])]
        param()

        $calls = [System.Collections.Generic.List[hashtable]]::new()
        @{
            Calls  = $calls
            Script = {
                param($Arguments)

                $calls.Add($Arguments)
            }.GetNewClosure()
        }
    }

    function Invoke-TemplateCase {
        [CmdletBinding()]
        [OutputType([hashtable])]
        param()

        $promotion = Get-PromotionRecorder
        $failure = $null
        try {
            Invoke-TemplatePromotion -PackagesURL $script:packagesUrl -Username 'user' -Password $script:password `
                -PackageName $script:templateName -ReleaseVersion '8.1.0' -Promote $promotion.Script
        }
        catch {
            $failure = $_
        }

        @{ Promotion = $promotion; Failure = $failure }
    }

    function New-ReleaseSource {
        [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Writes only the disposable Pester TestDrive fixture.')]
        param([Parameter(Mandatory)] [string] $Root)

        $path = Join-Path $Root 'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/EdFi.DmsConfigurationService.SecurityMetadataTools.csproj'
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
        Set-Content -LiteralPath $path -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><SecurityMetadataToolsPatchVersion>2</SecurityMetadataToolsPatchVersion></PropertyGroup></Project>'

        $files = @{
            'src/plugins/Directory.Build.props'                                                                          = '<Project><PropertyGroup><VersionPrefix>1.1.0</VersionPrefix></PropertyGroup></Project>'
            'src/dms/core/EdFi.DataManagementService.CustomValidation/EdFi.DataManagementService.CustomValidation.csproj' = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><VersionPrefix>1.2.0</VersionPrefix></PropertyGroup></Project>'
            'src/dms/core/EdFi.DataManagementService.Identity/EdFi.DataManagementService.Identity.csproj'                = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><VersionPrefix>1.3.0</VersionPrefix></PropertyGroup></Project>'
            'src/config/contracts/EdFi.DmsConfigurationService.Secrets/EdFi.DmsConfigurationService.Secrets.csproj'      = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><Version>1.4.0</Version></PropertyGroup></Project>'
        }
        foreach ($relative in $files.Keys) {
            $file = Join-Path $Root $relative
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $file) | Out-Null
            Set-Content -LiteralPath $file -Value $files[$relative]
        }
    }
}

Describe 'Invoke-TemplatePromotion' {
    It 'promotes the template alone into the release view at the release version' {
        $case = Invoke-TemplateCase

        $case.Failure | Should -BeNullOrEmpty
        $case.Promotion.Calls | Should -HaveCount 1
        $call = $case.Promotion.Calls[0]
        $call.PackageName | Should -BeExactly $script:templateName
        $call.ViewId | Should -BeExactly 'release'
        $call.ReleaseRef | Should -BeExactly 'v8.1.0'
        $call.PackagesURL | Should -BeExactly $script:packagesUrl
        $call.Username | Should -BeExactly 'user'
    }

    It 'has no companion rule and no probe of the feed' {
        $parameters = (Get-Command Invoke-TemplatePromotion).Parameters.Keys

        @($parameters | Where-Object { $_ -like '*Companion*' }) | Should -HaveCount 0
        $parameters | Should -Not -Contain 'Probe'
    }

    It 'promotes nothing under -WhatIf' {
        $promotion = Get-PromotionRecorder

        Invoke-TemplatePromotion -PackagesURL $script:packagesUrl -Username 'user' -Password $script:password -PackageName $script:templateName `
            -ReleaseVersion '8.1.0' -Promote $promotion.Script -WhatIf | Out-Null

        $promotion.Calls | Should -HaveCount 0
    }
}

Describe 'Invoke-ReleasePackagePromotion' {
    BeforeAll {
        $script:manifest = Get-ReleaseManifest
        function Get-Entry {
            param([string] $Name)
            $script:manifest.Packages | Where-Object Name -ceq $Name
        }

        function Invoke-Dispatch {
            [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Read inside the closure, and the closure parameters are the injected seam signature.')]
            [CmdletBinding()]
            [OutputType([hashtable])]
            param(
                [Parameter(Mandatory)] [string] $Name,
                [string[]] $LocalVersions = @(),
                [string[]] $ReleaseVersions = @(),
                [switch] $DryRun
            )

            $promotion = Get-PromotionRecorder
            $localVersions = $LocalVersions
            $releaseVersions = $ReleaseVersions
            $lookup = {
                param([string] $ViewIndexUrl, [string] $PackageName, [string] $ApiKey)

                if ($ViewIndexUrl -like '*@Release/*' -and $releaseVersions.Count -gt 0) {
                    return @{ Found = $true; Versions = $releaseVersions }
                }

                if ($ViewIndexUrl -like '*@Local/*' -and $localVersions.Count -gt 0) {
                    return @{ Found = $true; Versions = $localVersions }
                }

                return @{ Found = $false; Versions = @() }
            }.GetNewClosure()

            $result = Invoke-ReleasePackagePromotion -Package (Get-Entry $Name) -ReleaseVersion '8.1.0' -SourceRoot $script:source `
                -PackagesURL $script:packagesUrl -ServiceIndexUrl $script:serviceIndexUrl -Username 'user' -Password $script:password -ApiKey 'key' `
                -GetViewVersions $lookup -Promote $promotion.Script -WhatIf:$DryRun 6>$null

            @{ Promotion = $promotion; Result = $result }
        }
    }

    BeforeEach {
        $script:source = Join-Path $TestDrive "source-$([guid]::NewGuid().ToString('N'))"
        New-ReleaseSource -Root $script:source
    }

    It 'promotes <Name> (<Kind>) through the checked promotion at the release version, in the release view' -ForEach @(
        @{ Name = 'EdFi.Api'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.DocumentCacheAdmin'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.Sdk.Standard.5.2.0'; Kind = 'Sdk' }
    ) {
        (Get-Entry $Name).Kind | Should -BeExactly $Kind

        $case = Invoke-Dispatch -Name $Name -LocalVersions @('8.1.0')

        $case.Promotion.Calls | Should -HaveCount 1
        $call = $case.Promotion.Calls[0]
        $call.PackageName | Should -BeExactly $Name
        $call.ViewId | Should -BeExactly 'release'
        $call.Version | Should -BeExactly '8.1.0'
        $call.PackagesURL | Should -BeExactly $script:packagesUrl
        $call.Username | Should -BeExactly 'user'
        $call.Password | Should -BeOfType [securestring]
        $case.Result | Should -BeExactly "$Name 8.1.0 promoted to the Release view."
    }

    It 'leaves <Name> (<Kind>) alone when the release version is already in the release view, so a rerun promotes only the rest' -ForEach @(
        @{ Name = 'EdFi.Api'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.Sdk.Standard.5.2.0'; Kind = 'Sdk' }
    ) {
        $case = Invoke-Dispatch -Name $Name -ReleaseVersions @('8.1.0') -LocalVersions @('8.1.0')

        $case.Promotion.Calls | Should -HaveCount 0
        $case.Result | Should -BeExactly "$Name 8.1.0 is already in the Release view; nothing to do."
    }

    It 'fails <Name> (<Kind>) when the release version is on no view, rather than reporting success' -ForEach @(
        @{ Name = 'EdFi.Api.DocumentCacheAdmin'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.TestSdk.Standard.6.1.0'; Kind = 'Sdk' }
    ) {
        { Invoke-Dispatch -Name $Name -LocalVersions @('8.0.9') } | Should -Throw "*$Name 8.1.0 is in neither the Release nor the Local view*"
    }

    It 'promotes nothing for <Name> (<Kind>) under -WhatIf' -ForEach @(
        @{ Name = 'EdFi.Api'; Kind = 'ReleaseVersion' }
        @{ Name = 'EdFi.Api.Minimal.Template.PostgreSql.6.1.0'; Kind = 'Template' }
        @{ Name = 'EdFi.Api.SecurityMetadataTools'; Kind = 'SecurityMetadataTools' }
        @{ Name = 'EdFi.Api.Plugins'; Kind = 'Contract' }
    ) {
        (Get-Entry $Name).Kind | Should -BeExactly $Kind

        $case = Invoke-Dispatch -Name $Name -LocalVersions @('8.1.0', '8.1.2', '1.1.0') -DryRun

        $case.Promotion.Calls | Should -HaveCount 0
    }

    It 'promotes each Template through the template promotion alone, with no probe request for a companion: <Name>' -ForEach @(
        @{ Name = 'EdFi.Api.Minimal.Template.PostgreSql.6.1.0' }
        @{ Name = 'EdFi.Api.Populated.Template.PostgreSql.5.2.0' }
        @{ Name = 'EdFi.Api.Populated.Template.MsSql.5.2.0' }
        @{ Name = 'EdFi.Api.Minimal.Template.MsSql.6.1.0' }
    ) {
        (Get-Entry $Name).Kind | Should -BeExactly 'Template'

        $case = Invoke-Dispatch -Name $Name

        $case.Promotion.Calls.PackageName | Should -Be @($Name)
        $case.Promotion.Calls.ReleaseRef | Should -Be @('v8.1.0')
    }

    It 'promotes the Security Metadata Tools package through the contract promotion at its derived version' {
        (Get-Entry 'EdFi.Api.SecurityMetadataTools').Kind | Should -BeExactly 'SecurityMetadataTools'

        $case = Invoke-Dispatch -Name 'EdFi.Api.SecurityMetadataTools' -LocalVersions @('8.1.2')

        $case.Promotion.Calls | Should -HaveCount 1
        $call = $case.Promotion.Calls[0]
        $call.PackageName | Should -BeExactly 'EdFi.Api.SecurityMetadataTools'
        $call.Version | Should -BeExactly '8.1.2'
        $call.ReleaseRef | Should -BeExactly '8.1.2'
        $call.ViewId | Should -BeExactly 'release'
        $case.Result | Should -Match 'promoted to the Release view'
    }

    It 'promotes the <Name> contract through the contract promotion at the version its own source declares' -ForEach @(
        @{ Name = 'EdFi.Api.Plugins'; Declared = '1.1.0' }
        @{ Name = 'EdFi.Api.CustomValidation'; Declared = '1.2.0' }
        @{ Name = 'EdFi.Api.Identity'; Declared = '1.3.0' }
        @{ Name = 'EdFi.Api.Secrets'; Declared = '1.4.0' }
    ) {
        (Get-Entry $Name).Kind | Should -BeExactly 'Contract'

        $case = Invoke-Dispatch -Name $Name -LocalVersions @($Declared)

        $case.Promotion.Calls | Should -HaveCount 1
        $case.Promotion.Calls[0].PackageName | Should -BeExactly $Name
        $case.Promotion.Calls[0].Version | Should -BeExactly $Declared
    }

    It 'fails a contract whose declared version is on no view, rather than reporting success' {
        { Invoke-Dispatch -Name 'EdFi.Api.Plugins' -LocalVersions @('0.0.1') } | Should -Throw '*neither the Release nor the Local view*'
    }

    It 'refuses a version that is not a semantic version without a v prefix' {
        { Invoke-ReleasePackagePromotion -Package (Get-Entry 'EdFi.Api') -ReleaseVersion 'v8.1.0' -SourceRoot $script:source `
                -PackagesURL $script:packagesUrl -ServiceIndexUrl $script:serviceIndexUrl -Username 'user' -Password $script:password -ApiKey 'key' } |
            Should -Throw '*must be a semantic version*'
    }
}
