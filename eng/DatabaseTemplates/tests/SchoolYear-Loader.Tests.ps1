# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Pester mock scriptblocks keep delegate-compatible signatures.')]
param()

# DMS-1633: the reusable SchoolYear loader and the standalone Load-SchoolYears.ps1 CLI must both
# deliver the inclusive 1991..2050 default set while keeping explicit ranges effective.

Describe "Invoke-SchoolYearLoader default and explicit ranges" {
    BeforeAll {
        $script:engDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../.."))
        Import-Module (Join-Path $script:engDir "SchoolYear-Loader.psm1") -Force

        function script:Assert-FullDefaultYearSet {
            param($Bodies, [int]$Expected)
            $Bodies.Count | Should -Be 60
            ($Bodies.schoolYear -join ',') | Should -Be ((1991..2050) -join ',')
            @($Bodies.schoolYear | Select-Object -Unique).Count | Should -Be 60
            ($Bodies[46..47].schoolYear -join ',') | Should -Be '2037,2038'
            foreach ($body in $Bodies) {
                $body.schoolYearDescription | Should -Be "$($body.schoolYear - 1)-$($body.schoolYear)"
            }
            @($Bodies | Where-Object currentSchoolYear).Count | Should -Be 1
            ($Bodies | Where-Object currentSchoolYear).schoolYear | Should -Be $Expected
        }
    }

    BeforeEach {
        $script:apiCalls = [System.Collections.Generic.List[hashtable]]::new()
        $script:failAtYear = 0
        # Intercept Invoke-Api inside the real loader module; the loader itself is NOT mocked.
        Mock Invoke-Api -ModuleName SchoolYear-Loader {
            $year = ($Body | ConvertFrom-Json).schoolYear
            $script:apiCalls.Add(@{
                    BaseUrl     = [string]$BaseUrl
                    RelativeUrl = $RelativeUrl
                    Method      = $Method
                    ContentType = $ContentType
                    Headers     = $Headers
                    Body        = $Body
                })
            if ($script:failAtYear -ne 0 -and $year -eq $script:failAtYear) {
                throw "simulated API failure at $year"
            }
        }
        Mock Write-Host -ModuleName SchoolYear-Loader {}
    }

    It "SY-L01 delivers the exact default 1991..2050 set with the supplied current year" {
        Invoke-SchoolYearLoader -CurrentSchoolYear 2040 -DmsUrl "http://dms" -DmsToken "tok"

        $script:apiCalls.Count | Should -Be 60
        foreach ($call in $script:apiCalls) {
            $call.RelativeUrl | Should -Be "data/ed-fi/schoolYearTypes"
            $call.Method | Should -Be "Post"
            $call.ContentType | Should -Be "application/json"
            $call.Headers.Authorization | Should -Be "bearer tok"
            $call.BaseUrl | Should -Be ([uri]"http://dms").ToString()
            $call.Body | Should -Match '"schoolYear":\s*\d{4}[,\s}]'
        }
        $bodies = @($script:apiCalls | ForEach-Object { $_.Body | ConvertFrom-Json })
        Assert-FullDefaultYearSet -Bodies $bodies -Expected 2040
    }

    It "SY-L02 keeps explicit bounds, and flags nothing when the current year is outside the range" {
        Invoke-SchoolYearLoader -StartYear 2024 -EndYear 2026 -CurrentSchoolYear 2025 -DmsUrl "http://dms" -DmsToken "tok"
        $bodies = @($script:apiCalls | ForEach-Object { $_.Body | ConvertFrom-Json })
        ($bodies.schoolYear -join ',') | Should -Be '2024,2025,2026'
        ($bodies | Where-Object currentSchoolYear).schoolYear | Should -Be 2025

        $script:apiCalls.Clear()
        Invoke-SchoolYearLoader -CurrentSchoolYear 2199 -DmsUrl "http://dms" -DmsToken "tok"
        $outside = @($script:apiCalls | ForEach-Object { $_.Body | ConvertFrom-Json })
        $outside.Count | Should -Be 60
        @($outside | Where-Object currentSchoolYear).Count | Should -Be 0
    }

    It "SY-L02 delegates the automatic current year to Get-CurrentSchoolYear" {
        Mock Get-CurrentSchoolYear -ModuleName SchoolYear-Loader { 2033 }
        Invoke-SchoolYearLoader -DmsUrl "http://dms" -DmsToken "tok"
        $bodies = @($script:apiCalls | ForEach-Object { $_.Body | ConvertFrom-Json })
        ($bodies | Where-Object currentSchoolYear).schoolYear | Should -Be 2033
        Should -Invoke Get-CurrentSchoolYear -ModuleName SchoolYear-Loader -Times 1 -Exactly
    }

    It "SY-L02 pins the July 1 school-year rollover in the real Get-CurrentSchoolYear" {
        Import-Module (Join-Path $script:engDir "Dms-Management.psm1") -Force
        InModuleScope Dms-Management {
            Mock Get-Date { [datetime]'2026-06-30' }
            Get-CurrentSchoolYear | Should -Be 2026
            Mock Get-Date { [datetime]'2026-07-01' }
            Get-CurrentSchoolYear | Should -Be 2027
        }
    }

    It "SY-L03 stops and propagates the failure at the failing year" {
        $script:failAtYear = 2038
        Mock Write-Error -ModuleName SchoolYear-Loader {}
        { Invoke-SchoolYearLoader -CurrentSchoolYear 2040 -DmsUrl "http://dms" -DmsToken "tok" } |
            Should -Throw -ExpectedMessage "*simulated API failure at 2038*"
        $years = @($script:apiCalls | ForEach-Object { ($_.Body | ConvertFrom-Json).schoolYear })
        $years[-1] | Should -Be 2038
        @($years | Where-Object { $_ -ge 2039 }).Count | Should -Be 0
    }
}

Describe "Load-SchoolYears.ps1 default and explicit forwarding" {
    BeforeAll {
        $script:engDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../.."))

        # Stages the UNCHANGED current CLI beside fixture modules, and runs it in a child process so
        # its `exit 1` cannot terminate Pester. The fixture modules replace only what the CLI
        # imports; any other command the CLI tried to call would fail as not found.
        function script:Invoke-StagedCli {
            param([string[]]$CliArguments = @())

            $stage = Join-Path ([System.IO.Path]::GetTempPath()) "sy-cli-$([Guid]::NewGuid().ToString('N'))"
            New-Item -ItemType Directory -Path $stage | Out-Null
            try {
                Copy-Item -LiteralPath (Join-Path $script:engDir "Load-SchoolYears.ps1") -Destination $stage

                @'
function Write-Call { param([string]$Name) Add-Content -LiteralPath (Join-Path $PSScriptRoot 'calls.log') -Value $Name }
function Add-CmsClient { param([string]$CmsUrl) Write-Call 'Add-CmsClient' }
function Get-CmsToken { param([string]$CmsUrl) Write-Call 'Get-CmsToken'; 'cms-token' }
function Add-Vendor { param([string]$CmsUrl, [string]$Company, [string]$AccessToken) Write-Call 'Add-Vendor'; 7 }
function Add-Application { param([string]$CmsUrl, $VendorId, [string]$AccessToken, [string]$ClaimSetName) Write-Call 'Add-Application'; @{ Key = 'k'; Secret = 's' } }
function Get-DmsToken { param([string]$DmsUrl, [string]$Key, [string]$Secret) Write-Call 'Get-DmsToken'; 'dms-token' }
function Get-CurrentSchoolYear { 2027 }
Export-ModuleMember -Function Add-CmsClient, Get-CmsToken, Add-Vendor, Add-Application, Get-DmsToken, Get-CurrentSchoolYear
'@ | Set-Content -LiteralPath (Join-Path $stage "Dms-Management.psm1") -Encoding utf8

                @'
function Invoke-SchoolYearLoader {
    param([int]$StartYear, [int]$EndYear, [int]$CurrentSchoolYear, [string]$DmsUrl, [string]$DmsToken)
    Add-Content -LiteralPath (Join-Path $PSScriptRoot 'calls.log') -Value 'Invoke-SchoolYearLoader'
    $PSBoundParameters | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'loader-args.json')
}
Export-ModuleMember -Function Invoke-SchoolYearLoader
'@ | Set-Content -LiteralPath (Join-Path $stage "SchoolYear-Loader.psm1") -Encoding utf8

                $output = & pwsh -NoProfile -File (Join-Path $stage "Load-SchoolYears.ps1") @CliArguments 2>&1 | Out-String
                $exitCode = $LASTEXITCODE
                $argsPath = Join-Path $stage "loader-args.json"
                $callsPath = Join-Path $stage "calls.log"
                return [pscustomobject]@{
                    ExitCode   = $exitCode
                    Output     = $output
                    LoaderArgs = (Test-Path -LiteralPath $argsPath) ? (Get-Content -LiteralPath $argsPath -Raw | ConvertFrom-Json) : $null
                    Calls      = (Test-Path -LiteralPath $callsPath) ? @(Get-Content -LiteralPath $callsPath) : @()
                }
            }
            finally {
                Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    It "SY-C01 forwards the 1991..2050 default and the computed current year" {
        $run = Invoke-StagedCli
        $run.ExitCode | Should -Be 0 -Because $run.Output
        $run.LoaderArgs.StartYear | Should -Be 1991
        $run.LoaderArgs.EndYear | Should -Be 2050
        $run.LoaderArgs.CurrentSchoolYear | Should -Be 2027
        $run.LoaderArgs.DmsUrl | Should -Be "http://localhost:8080"
    }

    It "SY-C02 forwards explicit start, end and current year unchanged" {
        $run = Invoke-StagedCli -CliArguments @("-StartYear", "2024", "-EndYear", "2026", "-CurrentSchoolYear", "2025")
        $run.ExitCode | Should -Be 0 -Because $run.Output
        $run.LoaderArgs.StartYear | Should -Be 2024
        $run.LoaderArgs.EndYear | Should -Be 2026
        $run.LoaderArgs.CurrentSchoolYear | Should -Be 2025
    }

    It "SY-C03 still rejects a current year outside an explicit range before any service call" {
        $run = Invoke-StagedCli -CliArguments @("-StartYear", "2024", "-EndYear", "2026", "-CurrentSchoolYear", "2030")
        $run.ExitCode | Should -Be 1
        $run.Output | Should -Match "CurrentSchoolYear \(2030\) must be between StartYear \(2024\) and EndYear \(2026\)"
        $run.Calls.Count | Should -Be 0
        $run.LoaderArgs | Should -BeNullOrEmpty
    }
}
