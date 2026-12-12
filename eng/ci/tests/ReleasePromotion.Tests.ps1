# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Promotion of one package of a release. A template promotes its attestation companion first when
# the feed has one at the release version, so the template cannot reach the release view without
# it; a template that must have its companion is refused without one. The dispatcher chooses the
# promotion by the manifest kind of the package and gives it the version the release promotes.
# Every package but a template goes through the checked promotion, so a version already in the
# release view is left alone and a version on no view fails.
#
# Every case runs against an injected probe, lookup and promotion, so nothing here reaches a feed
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

    # A probe that answers the status a case names and records every URI it was asked.
    function Get-ProbeRecorder {
        [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Read inside the closure, and the closure parameters are the injected seam signature.')]
        [CmdletBinding()]
        [OutputType([hashtable])]
        param([Parameter(Mandatory)] [int] $StatusCode)

        $uris = [System.Collections.Generic.List[string]]::new()
        @{
            Uris   = $uris
            Script = {
                param([string] $Uri, [pscredential] $Credential)

                $uris.Add($Uri)
                [pscustomobject]@{ StatusCode = $StatusCode }
            }.GetNewClosure()
        }
    }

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
        param(
            [Parameter(Mandatory)] [int] $StatusCode,
            [Parameter(Mandatory)] [ValidateSet('Optional', 'Required')] [string] $Companion
        )

        $probe = Get-ProbeRecorder -StatusCode $StatusCode
        $promotion = Get-PromotionRecorder
        $failure = $null
        $information = @()
        try {
            $information = Invoke-TemplatePromotion -PackagesURL $script:packagesUrl -Username 'user' -Password $script:password `
                -PackageName $script:templateName -ReleaseVersion '8.1.0' -AttestationCompanion $Companion `
                -Probe $probe.Script -Promote $promotion.Script 6>&1
        }
        catch {
            $failure = $_
        }

        @{ Probe = $probe; Promotion = $promotion; Failure = $failure; Information = ($information | Out-String) }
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
    Context 'the companion is on the feed' {
        It 'promotes the companion first and the template second, both into the release view at the release version (<Companion>)' -ForEach @(
            @{ Companion = 'Optional' }
            @{ Companion = 'Required' }
        ) {
            $case = Invoke-TemplateCase -StatusCode 200 -Companion $Companion

            $case.Failure | Should -BeNullOrEmpty
            $case.Promotion.Calls | Should -HaveCount 2
            $case.Promotion.Calls[0].PackageName | Should -BeExactly "$script:templateName.Attestation"
            $case.Promotion.Calls[1].PackageName | Should -BeExactly $script:templateName
            foreach ($call in $case.Promotion.Calls) {
                $call.ViewId | Should -BeExactly 'release'
                $call.ReleaseRef | Should -BeExactly 'v8.1.0'
                $call.PackagesURL | Should -BeExactly $script:packagesUrl
                $call.Username | Should -BeExactly 'user'
            }
            $case.Information | Should -Not -Match 'Unattested-era release'
        }

        It 'asks the feed for the companion at the release version' {
            $case = Invoke-TemplateCase -StatusCode 200 -Companion Optional

            $case.Probe.Uris | Should -HaveCount 1
            $case.Probe.Uris[0] | Should -BeExactly "$script:packagesUrl/nuget/packages/$script:templateName.Attestation/versions/8.1.0?api-version=5.0-preview.1"
        }
    }

    Context 'the companion is not on the feed' {
        It 'promotes the template alone and says the release is from the unattested era when the companion is optional' {
            $case = Invoke-TemplateCase -StatusCode 404 -Companion Optional

            $case.Failure | Should -BeNullOrEmpty
            $case.Promotion.Calls | Should -HaveCount 1
            $case.Promotion.Calls[0].PackageName | Should -BeExactly $script:templateName
            $case.Information | Should -Match ([regex]::Escape("::notice title=Unattested-era release::Companion attestation package $script:templateName.Attestation@8.1.0 is not on the feed; promoting the template package only."))
        }

        It 'refuses to promote a template that requires its companion, and promotes nothing' {
            $case = Invoke-TemplateCase -StatusCode 404 -Companion Required

            $case.Failure | Should -Not -BeNullOrEmpty
            $case.Failure.Exception.Message | Should -Match "Cannot promote template $([regex]::Escape($script:templateName))@8\.1\.0 without its published companion attestation"
            $case.Promotion.Calls | Should -HaveCount 0
        }
    }

    Context 'the probe fails' {
        It 'throws on HTTP <StatusCode> and promotes nothing (<Companion>)' -ForEach @(
            @{ StatusCode = 500; Companion = 'Optional' }
            @{ StatusCode = 500; Companion = 'Required' }
            @{ StatusCode = 401; Companion = 'Optional' }
            @{ StatusCode = 204; Companion = 'Optional' }
        ) {
            $case = Invoke-TemplateCase -StatusCode $StatusCode -Companion $Companion

            $case.Failure | Should -Not -BeNullOrEmpty
            $case.Failure.Exception.Message | Should -Match "Companion attestation package probe failed with HTTP $StatusCode for $([regex]::Escape($script:templateName)).Attestation@8\.1\.0"
            $case.Promotion.Calls | Should -HaveCount 0
        }
    }

    It 'does not accept a package without a companion rule' {
        { Invoke-TemplatePromotion -PackagesURL $script:packagesUrl -Username 'user' -Password $script:password -PackageName $script:templateName -ReleaseVersion '8.1.0' -AttestationCompanion None } |
            Should -Throw
    }

    It 'promotes nothing under -WhatIf' {
        $probe = Get-ProbeRecorder -StatusCode 200
        $promotion = Get-PromotionRecorder

        Invoke-TemplatePromotion -PackagesURL $script:packagesUrl -Username 'user' -Password $script:password -PackageName $script:templateName `
            -ReleaseVersion '8.1.0' -AttestationCompanion Optional -Probe $probe.Script -Promote $promotion.Script -WhatIf | Out-Null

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
                [int] $ProbeStatus = 200,
                [string[]] $LocalVersions = @(),
                [string[]] $ReleaseVersions = @(),
                [switch] $DryRun
            )

            $probe = Get-ProbeRecorder -StatusCode $ProbeStatus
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
                -Probe $probe.Script -GetViewVersions $lookup -Promote $promotion.Script -WhatIf:$DryRun 6>$null

            @{ Probe = $probe; Promotion = $promotion; Result = $result }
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

        $case.Probe.Uris | Should -HaveCount 0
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

    It 'promotes a Template through the template promotion, with the companion first' {
        $name = 'EdFi.Api.Minimal.Template.PostgreSql.6.1.0'
        (Get-Entry $name).Kind | Should -BeExactly 'Template'

        $case = Invoke-Dispatch -Name $name -ProbeStatus 200

        $case.Probe.Uris | Should -HaveCount 1
        $case.Probe.Uris[0] | Should -BeLike "*/$name.Attestation/versions/8.1.0?*"
        $case.Promotion.Calls.PackageName | Should -Be @("$name.Attestation", $name)
        $case.Promotion.Calls.ReleaseRef | Should -Be @('v8.1.0', 'v8.1.0')
    }

    It 'passes the manifest companion rule to the template promotion: <Name> without a companion <Outcome>' -ForEach @(
        @{ Name = 'EdFi.Api.Populated.Template.PostgreSql.5.2.0'; Outcome = 'promotes alone'; Throws = $false }
        @{ Name = 'EdFi.Api.Populated.Template.MsSql.5.2.0'; Outcome = 'is refused'; Throws = $true }
    ) {
        if ($Throws) {
            { Invoke-Dispatch -Name $Name -ProbeStatus 404 } | Should -Throw '*without its published companion attestation*'
        }
        else {
            $case = Invoke-Dispatch -Name $Name -ProbeStatus 404
            $case.Promotion.Calls.PackageName | Should -Be @($Name)
        }
    }

    It 'promotes the Security Metadata Tools package through the contract promotion at its derived version' {
        (Get-Entry 'EdFi.Api.SecurityMetadataTools').Kind | Should -BeExactly 'SecurityMetadataTools'

        $case = Invoke-Dispatch -Name 'EdFi.Api.SecurityMetadataTools' -LocalVersions @('8.1.2')

        $case.Probe.Uris | Should -HaveCount 0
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
