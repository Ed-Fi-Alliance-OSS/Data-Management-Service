# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Publication guardrails for the database-template build workflows. DMS does not sign template
# packages, so the workflows hold no signing job, attestation companion package, signing secret,
# or signing environment. What remains is declarative CI wiring that no invoked-script test can
# reach: which jobs publication waits for, which runs may publish, where the Azure publishing
# token goes, that the SQL Server callers run each job exactly when the PostgreSQL callers do, and
# that SBOM and provenance attachment stays tied to its input. Following
# DmsPullRequestMssqlWorkflow.Tests.ps1, no YAML parser is assumed: assertions run over the raw
# workflow text.

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidGlobalVars', '', Justification = 'The publication stubs replace dotnet as a global function that the extracted workflow script resolves; global variables carry the model feed between them and are removed in AfterEach.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Pester stubs intentionally keep production-compatible signatures.')]
param()

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'WorkflowExpression.psm1') -Force

    $script:removedSigningTerms = 'TEMPLATE_ATTESTATION|template-attestation-signing|sign-template-package|build-attestation-companion'

    function script:Test-PublishCondition {
        # Evaluates the publish job's condition for one set of upstream job results and one
        # event and ref. The defaults are a push to main.
        param(
            [bool]$PublishPackage,
            [string]$Expression,
            [hashtable]$Results,
            [string]$EventName = "push",
            [string]$Ref = "refs/heads/main",
            [string]$RefType = "branch",
            [string]$Engine = "postgresql",
            [string]$Owner = "Ed-Fi-Alliance-OSS"
        )

        $run = @{
            "inputs.publish_package" = $PublishPackage
            "inputs.database_engine" = $Engine
            "github.repository_owner" = $Owner
            "github.event_name" = $EventName
            "github.ref" = $Ref
            "github.ref_type" = $RefType
        }
        foreach ($job in $Results.Keys) { $run["needs.$job.result"] = $Results[$job] }
        return Test-WorkflowExpression -Expression $Expression -Run $run
    }

    function script:Get-WorkflowJobBlock {
        # One whole job, up to the next job, without the comment block that introduces the next job.
        param([string]$Content, [string]$JobName)

        $start = $Content.IndexOf("`n  ${JobName}:`n")
        $start | Should -BeGreaterThan 0
        $next = [regex]::Match($Content.Substring($start + 1), "\n  [a-z-]+:\n")
        $block = if ($next.Success) { $Content.Substring($start + 1, $next.Index) } else { $Content.Substring($start + 1) }
        return ($block -replace '(\n(  #[^\n]*)?)+$', '')
    }

    function script:Get-WorkflowStepBlock {
        # One whole step (name, keys, and run block), up to the next step at the same depth,
        # without the comment block that introduces the next step.
        param([string]$Content, [string]$StepName)

        $start = $Content.IndexOf("      - name: $StepName`n")
        $start | Should -BeGreaterThan 0
        $next = [regex]::Match($Content.Substring($start + 1), "\n      - name: |\n\n  [a-z-]+:\n|\n\n  #")
        $block = if ($next.Success) { $Content.Substring($start, $next.Index + 1) } else { $Content.Substring($start) }
        return ($block -replace '(\n(      #[^\n]*)?)+$', '')
    }
}

Describe "template build workflows publish without signing (<WorkflowFile>)" -ForEach @(
    @{ WorkflowFile = "build-minimal-template.yml"; PushStepName = "Push Minimal Template Package to Azure" }
    @{ WorkflowFile = "build-populated-template.yml"; PushStepName = "Push Populated Template Package to Azure" }
) {
    BeforeAll {
        $script:workflowPath = [System.IO.Path]::GetFullPath(
            (Join-Path $PSScriptRoot "../../../.github/workflows/$WorkflowFile"))
        $script:content = Get-Content -LiteralPath $script:workflowPath -Raw
        $script:publishJob = Get-WorkflowJobBlock -Content $script:content -JobName "publish-template-package"
        $script:publishCondition = Get-WorkflowJobCondition $script:publishJob
    }

    It "defines no signing job, attestation companion job, or recorded package identity" {
        $script:content | Should -Not -Match '(?m)^  sign-template-package:'
        $script:content | Should -Not -Match '(?m)^  build-attestation-companion:'
        $script:content | Should -Not -Match 'package-identity|package-sha256' -Because "only the signing jobs read the recorded package identity"
        $script:content | Should -Not -Match '\.Attestation\.|nupkg\.attestation\.json|AttestationDocument' -Because "no attestation document or companion package exists"
    }

    It "references no signing secret, variable, environment, or removed job" {
        $script:content | Should -Not -Match $script:removedSigningTerms
    }

    It "makes publish-template-package wait for the build alone, which attests the package before it uploads it" {
        $script:publishJob.Contains("`n      - build-template`n") | Should -BeTrue -Because "publication waits for the build"
        @([regex]::Matches($script:publishJob, '(?m)^      - \S+\r?$')).Count | Should -Be 1 -Because "publication waits for no other job"
        $script:content | Should -Not -Match '(?m)^  generate-package-(sbom|provenance):' -Because "the SBOM and attestations are made and verified in the build job"
        $script:publishJob | Should -Not -Match 'sign-template-package|build-attestation-companion'
        $script:publishCondition | Should -Not -BeNullOrEmpty
        $script:publishCondition | Should -Not -Match 'sign-template-package|build-attestation-companion'
    }

    It "publishes for <Case>: <Publishes>" -ForEach @(
        @{ Case = "a successful build"; PublishPackage = $true; Build = "success"; Engine = "postgresql"; Publishes = $true }
        @{ Case = "a successful SQL Server build"; PublishPackage = $true; Build = "success"; Engine = "mssql"; Publishes = $true }
        @{ Case = "a failed build, which includes a failed SBOM or attestation step"; PublishPackage = $true; Build = "failure"; Engine = "postgresql"; Publishes = $false }
        @{ Case = "a run that does not publish"; PublishPackage = $false; Build = "success"; Engine = "postgresql"; Publishes = $false }
    ) {
        Test-PublishCondition -Expression $script:publishCondition -PublishPackage $PublishPackage -Engine $Engine -Results @{
            "build-template" = $Build
        } | Should -Be $Publishes
    }

    It "never publishes from a fork, whatever the event" -ForEach @(
        @{ EventName = "push"; Ref = "refs/tags/v8.1.0"; RefType = "tag" }
        @{ EventName = "workflow_dispatch"; Ref = "refs/heads/main"; RefType = "branch" }
    ) {
        Test-PublishCondition -Expression $script:publishCondition -PublishPackage $true -Owner "someone-else" -EventName $EventName -Ref $Ref -RefType $RefType -Results @{
            "build-template" = "success"
        } | Should -BeFalse
    }

    It "publishes a successful build only from <Case>: <Publishes>" -ForEach @(
        @{ Case = "a push to main"; EventName = "push"; Ref = "refs/heads/main"; RefType = "branch"; Publishes = $true }
        @{ Case = "a version tag push"; EventName = "push"; Ref = "refs/tags/v8.1.0"; RefType = "tag"; Publishes = $true }
        @{ Case = "a manual run on main"; EventName = "workflow_dispatch"; Ref = "refs/heads/main"; RefType = "branch"; Publishes = $true }
        @{ Case = "a manual run on a feature branch, never"; EventName = "workflow_dispatch"; Ref = "refs/heads/DMS-1647-1649"; RefType = "branch"; Publishes = $false }
        @{ Case = "a pull request, never"; EventName = "pull_request"; Ref = "refs/pull/1185/merge"; RefType = "branch"; Publishes = $false }
        @{ Case = "a pull request whose ref reads as main, never"; EventName = "pull_request"; Ref = "refs/heads/main"; RefType = "branch"; Publishes = $false }
        @{ Case = "a branch named like main, never"; EventName = "push"; Ref = "refs/heads/main-backport"; RefType = "branch"; Publishes = $false }
        @{ Case = "a branch whose ref reads as a version tag, never"; EventName = "workflow_dispatch"; Ref = "refs/tags/v8.1.0"; RefType = "branch"; Publishes = $false }
        @{ Case = "a non-version tag, never"; EventName = "push"; Ref = "refs/tags/dms-pre-1.0"; RefType = "tag"; Publishes = $false }
    ) {
        # The caller passes publish_package and the publishing secrets only from a trusted run;
        # this gate holds even if a caller did not.
        $publishCondition = $script:publishCondition
        Test-PublishCondition -Expression $publishCondition -PublishPackage $true -EventName $EventName -Ref $Ref -RefType $RefType -Results @{
            "build-template"              = "success"
            "generate-package-sbom"       = "success"
            "generate-package-provenance" = "success"
        } | Should -Be $Publishes
    }

    It "keeps SBOM and provenance attachment gated by attest_and_attach_release_assets" {
        $attachJob = Get-WorkflowJobBlock -Content $script:content -JobName "attach-sbom-and-provenance-to-release"
        Get-WorkflowJobCondition $attachJob | Should -Be "inputs.attest_and_attach_release_assets && startsWith(github.ref, 'refs/tags/')"
        $script:content | Should -Match '(?m)^      attest_and_attach_release_assets:\r?$'
    }

    It "gives the Azure publishing token only to the push step, inside the publishing environment" {
        $script:content | Should -Not -Match '(?m)^  (ARTIFACTS_API_KEY|ARTIFACTS_USERNAME|VSS_NUGET_EXTERNAL_FEED_ENDPOINTS):' -Because "no workflow-wide env may carry a publishing credential"
        $declaration = [regex]::Match($script:content, '(?m)^      AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN:\r?\n        required: (?<required>\w+)$')
        $declaration.Groups["required"].Value | Should -Be "false" -Because "non-publishing callers pass no Azure secret"

        $pushStep = Get-WorkflowStepBlock -Content $script:content -StepName $PushStepName
        $script:publishJob.Contains("`n    environment: publishing`n") | Should -BeTrue
        $script:publishJob.Contains($pushStep) | Should -BeTrue

        $references = [regex]::Matches($script:content, 'secrets\.AZURE_ARTIFACTS_[A-Z_]+')
        $references.Count | Should -Be 2
        foreach ($reference in $references) {
            $reference.Value | Should -Be 'secrets.AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN'
            $inPush = $script:content.IndexOf($pushStep) -le $reference.Index -and $reference.Index -lt $script:content.IndexOf($pushStep) + $pushStep.Length
            $inPush | Should -BeTrue -Because "$($reference.Value) belongs only to the push step"
        }
        $pushStep.Contains("ARTIFACTS_API_KEY: `${{ secrets.AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN }}") | Should -BeTrue
        $pushStep.Contains("VSS_NUGET_EXTERNAL_FEED_ENDPOINTS:") | Should -BeTrue
    }

    It "leaves the promotion of the template to on-release.yml: no job here reacts to a release or promotes" {
        $script:content | Should -Not -Match "github\.event_name\s*(==|!=)\s*'release'"
        $script:content | Should -Not -Match 'Invoke-Promote\b|promote-azure-package'
        $script:content | Should -Not -Match 'AZURE_ARTIFACTS_USER_NAME|ARTIFACTS_USERNAME' -Because "only the release promotion reads the feed user name"
        $script:content | Should -Not -Match 'ARTIFACTS_PACKAGES_URL' -Because "only the release promotion reads the packages URL"
    }

    It "pushes only the template, with no companion, coupling check, or --skip-duplicate" {
        $pushStep = Get-WorkflowStepBlock -Content $script:content -StepName $PushStepName
        $pushStep | Should -Not -Match 'companion|[Aa]ttestation'
        $pushStep | Should -Not -Match '(?m)^[^#\r\n]*--skip-duplicate' -Because "a duplicate version never passes silently"
        $pushStep.Contains("Package push failed for") | Should -BeTrue
        $script:publishJob | Should -Not -Match 'Attestation Artifact'
    }

    It "checks the feed for the version before pushing" {
        $pushStep = Get-WorkflowStepBlock -Content $script:content -StepName $PushStepName
        $pushStep | Should -Match 'PackageBaseAddress/3\.0\.0'
        $pushStep | Should -Match 'Invoke-WebRequest'
    }

    It "attaches the SBOM and provenance only after the package is published" {
        $attachJob = Get-WorkflowJobBlock -Content $script:content -JobName "attach-sbom-and-provenance-to-release"
        $attachJob.Contains("`n      - publish-template-package`n") | Should -BeTrue
        Get-WorkflowJobCondition $attachJob | Should -Not -Match 'always\(\)|!cancelled\(\)|failure\(\)' -Because "the implicit success() check makes a failed or skipped publication skip the attachment"
    }
}

Describe "no template workflow references the removed signing or publication-gating configuration" {
    It "leaves <WorkflowFile> free of signing secrets, variables, environments, and jobs" -ForEach @(
        @{ WorkflowFile = "build-minimal-template.yml" }
        @{ WorkflowFile = "build-populated-template.yml" }
        @{ WorkflowFile = "EdFi.Api.Minimal.Template.MsSql.yml" }
        @{ WorkflowFile = "EdFi.Api.Minimal.Template.PostgreSQL.yml" }
        @{ WorkflowFile = "EdFi.Api.Populated.Template.MsSql.yml" }
        @{ WorkflowFile = "EdFi.Api.Populated.Template.PostgreSQL.yml" }
    ) {
        $path = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../../.github/workflows/$WorkflowFile"))
        (Get-Content -LiteralPath $path -Raw) | Should -Not -Match $script:removedSigningTerms
    }

    It "reads no repository variable in <WorkflowFile> but the feed URL, so none can gate publication" -ForEach @(
        @{ WorkflowFile = "build-minimal-template.yml"; Variables = "AZURE_ARTIFACTS_FEED_URL" }
        @{ WorkflowFile = "build-populated-template.yml"; Variables = "AZURE_ARTIFACTS_FEED_URL" }
        @{ WorkflowFile = "EdFi.Api.Minimal.Template.MsSql.yml"; Variables = "" }
        @{ WorkflowFile = "EdFi.Api.Minimal.Template.PostgreSQL.yml"; Variables = "" }
        @{ WorkflowFile = "EdFi.Api.Populated.Template.MsSql.yml"; Variables = "" }
        @{ WorkflowFile = "EdFi.Api.Populated.Template.PostgreSQL.yml"; Variables = "" }
    ) {
        $path = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../../.github/workflows/$WorkflowFile"))
        $names = @([regex]::Matches((Get-Content -LiteralPath $path -Raw), '\bvars\.([A-Za-z0-9_]+)') |
                ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
        ($names -join ",") | Should -BeExactly $Variables
    }
}

Describe "SQL Server template callers run each job exactly when the PostgreSQL caller does (<MssqlFile>)" -ForEach @(
    @{ MssqlFile = "EdFi.Api.Minimal.Template.MsSql.yml"; PostgresqlFile = "EdFi.Api.Minimal.Template.PostgreSQL.yml" }
    @{ MssqlFile = "EdFi.Api.Populated.Template.MsSql.yml"; PostgresqlFile = "EdFi.Api.Populated.Template.PostgreSQL.yml" }
) {
    # The engines publish from the same events, so only engine values such as package names,
    # provenance files, paths filters and database_engine may differ between the callers.
    BeforeAll {
        function script:Read-CallerWorkflow([string]$FileName) {
            (Get-Content -LiteralPath ([System.IO.Path]::GetFullPath(
                        (Join-Path $PSScriptRoot "../../../.github/workflows/$FileName"))) -Raw) -replace "`r`n", "`n"
        }

        function script:Get-CallerJobId([string]$Content) {
            $jobs = $Content.Substring($Content.IndexOf("`njobs:`n"))
            @([regex]::Matches($jobs, '(?m)^  ([a-z0-9_-]+):$') | ForEach-Object { $_.Groups[1].Value })
        }

        $script:mssqlContent = Read-CallerWorkflow $MssqlFile
        $script:postgresqlContent = Read-CallerWorkflow $PostgresqlFile
        $script:postgresqlJobs = Get-CallerJobId $script:postgresqlContent
    }

    It "defines exactly the jobs of <PostgresqlFile>, in its order" {
        $script:postgresqlJobs | Should -Not -BeNullOrEmpty
        (Get-CallerJobId $script:mssqlContent) -join "," | Should -BeExactly ($script:postgresqlJobs -join ",")
    }

    It "gives each job the if: of the same job in <PostgresqlFile>" {
        foreach ($id in $script:postgresqlJobs) {
            $expected = [regex]::Match((Get-WorkflowJobBlock -Content $script:postgresqlContent -JobName $id), '(?m)^    if:.*$').Value
            $expected | Should -Not -BeNullOrEmpty -Because "every job of $PostgresqlFile states when it runs"
            [regex]::Match((Get-WorkflowJobBlock -Content $script:mssqlContent -JobName $id), '(?m)^    if:.*$').Value |
                Should -BeExactly $expected -Because "$id of $MssqlFile must run exactly when $id of $PostgresqlFile does"
        }
    }
}

Describe "populated template notify-results waits only for jobs that exist" {
    It "lists the build and publish jobs" {
        $content = Get-Content -LiteralPath ([System.IO.Path]::GetFullPath(
                (Join-Path $PSScriptRoot "../../../.github/workflows/build-populated-template.yml"))) -Raw
        $notify = Get-WorkflowJobBlock -Content $content -JobName "notify-results"
        $notify.Contains("needs: [build-template, publish-template-package]") | Should -BeTrue
    }
}

Describe "template publication never lets a duplicate version pass silently (<WorkflowFile>)" -ForEach @(
    # Both check the feed first: a version already there must be this run's exact bytes, so a
    # rerun after a push whose response was lost succeeds and a rebuild of that version fails.
    @{ WorkflowFile = "build-minimal-template.yml"; PushStepName = "Push Minimal Template Package to Azure" }
    @{ WorkflowFile = "build-populated-template.yml"; PushStepName = "Push Populated Template Package to Azure" }
) {
    # Runs the push step's own script. Its run block is cut from the workflow text and its
    # expressions are bound to test values. dotnet, Invoke-RestMethod, and Invoke-WebRequest are
    # replaced by a model feed keyed by package file name, where a duplicate push without
    # --skip-duplicate fails.
    BeforeAll {
        $workflowLines = @(Get-Content -LiteralPath ([System.IO.Path]::GetFullPath(
                    (Join-Path $PSScriptRoot "../../../.github/workflows/$WorkflowFile"))))
        $stepIndex = [array]::IndexOf($workflowLines, "      - name: $PushStepName")
        $stepIndex | Should -BeGreaterThan 0
        $runIndex = [array]::IndexOf($workflowLines, "        run: |", $stepIndex)
        $runIndex | Should -BeGreaterThan $stepIndex
        $bodyLines = [System.Collections.Generic.List[string]]::new()
        foreach ($line in $workflowLines[($runIndex + 1)..($workflowLines.Count - 1)]) {
            if ($line.Trim().Length -gt 0 -and -not $line.StartsWith("          ")) {
                break
            }
            $bodyLines.Add($(if ($line.Length -ge 10) { $line.Substring(10) } else { "" }))
        }

        $script:packageId = "EdFi.Api.Minimal.Template.PostgreSql.5.2.0"
        $script:feedUrl = "https://feed.test/nuget/v3/index.json"
        $script:pushScript = ($bodyLines -join "`n").
            Replace('${{ env.ARTIFACTS_FEED_URL }}', $script:feedUrl).
            Replace('${{ inputs.package_name }}', $script:packageId)
        $script:pushScript | Should -Not -Match '\$\{\{'

        $script:templateFile = "$script:packageId.1.2.3-alpha.4.nupkg"
        $script:lowerId = $script:packageId.ToLowerInvariant()
        $script:feedChecks = @(
            "index $script:feedUrl"
            "probe https://feed.test/flat/$script:lowerId/1.2.3-alpha.4/$script:lowerId.1.2.3-alpha.4.nupkg"
        )
        $script:push = "dotnet nuget push $script:templateFile --api-key test-key --source $script:feedUrl"
    }

    BeforeEach {
        $script:packageDirectory = Join-Path $TestDrive "publish-$([Guid]::NewGuid().ToString('n'))"
        New-Item -ItemType Directory -Path $script:packageDirectory | Out-Null
        [System.IO.File]::WriteAllBytes((Join-Path $script:packageDirectory $script:templateFile), [byte[]](1, 1, 1))

        $global:TemplatePublishFeed = @{}
        $global:TemplatePublishCalls = [System.Collections.Generic.List[string]]::new()
        $global:TemplatePublishProbeStatus = 0
        $global:TemplatePublishFeedReadHeaders = [System.Collections.Generic.List[object]]::new()
        $global:TemplatePublishBaseAddress = "https://feed.test/flat/"
        $script:savedEnvironment = @{}
        foreach ($name in @("ARTIFACTS_FEED_URL", "ARTIFACTS_API_KEY", "RUNNER_TEMP")) {
            $script:savedEnvironment[$name] = [System.Environment]::GetEnvironmentVariable($name)
        }
        $env:ARTIFACTS_FEED_URL = $script:feedUrl
        $env:ARTIFACTS_API_KEY = "test-key"
        $env:RUNNER_TEMP = (New-Item -ItemType Directory -Path (Join-Path $TestDrive "runner-temp-$([Guid]::NewGuid().ToString('n'))")).FullName

        # The stubs declare only what an anonymous feed read passes, plus -Headers so the test can
        # see a header, and are advanced functions so that any other argument, such as -Credential,
        # -Authentication or -UseDefaultCredentials, fails the call instead of landing in $args.
        Set-Item function:global:Invoke-RestMethod {
            [CmdletBinding()]
            param($Uri, $Headers)
            if ($null -ne $Headers) { $global:TemplatePublishFeedReadHeaders.Add($Headers) }
            $global:TemplatePublishCalls.Add("index $Uri")
            [pscustomobject]@{ resources = @([pscustomobject]@{ '@id' = $global:TemplatePublishBaseAddress; '@type' = "PackageBaseAddress/3.0.0" }) }
        }
        Set-Item function:global:Invoke-WebRequest {
            [CmdletBinding()]
            param($Uri, $Headers, $OutFile, [switch]$SkipHttpErrorCheck, [switch]$PassThru)
            if ($null -ne $Headers) { $global:TemplatePublishFeedReadHeaders.Add($Headers) }
            $global:TemplatePublishCalls.Add("probe $Uri")
            if ($global:TemplatePublishProbeStatus -ne 0) {
                return [pscustomobject]@{ StatusCode = $global:TemplatePublishProbeStatus }
            }
            $fileName = ([string]$Uri).Split("/")[-1]
            if (-not $global:TemplatePublishFeed.ContainsKey($fileName)) {
                return [pscustomobject]@{ StatusCode = 404 }
            }
            [System.IO.File]::WriteAllBytes($OutFile, $global:TemplatePublishFeed[$fileName])
            [pscustomobject]@{ StatusCode = 200 }
        }
        Set-Item function:global:dotnet {
            $global:TemplatePublishCalls.Add("dotnet $($args -join ' ')")
            $fileName = ([string]$args[2]).ToLowerInvariant()
            $global:LASTEXITCODE = 0
            if ($global:TemplatePublishFeed.ContainsKey($fileName)) {
                if ($args -notcontains "--skip-duplicate") {
                    $global:LASTEXITCODE = 1
                }
                return
            }
            $global:TemplatePublishFeed[$fileName] = [System.IO.File]::ReadAllBytes((Join-Path (Get-Location) $args[2]))
        }

        function script:Invoke-PushStep {
            Push-Location -LiteralPath $script:packageDirectory
            try {
                & ([scriptblock]::Create($script:pushScript))
            }
            finally {
                Pop-Location
            }
        }
    }

    AfterEach {
        foreach ($name in @("Invoke-RestMethod", "Invoke-WebRequest", "dotnet")) {
            # A scope qualifier in a Function: provider path is read as part of the name, so
            # "function:global:$name" matches nothing and the stubs would leak into later files.
            Remove-Item -LiteralPath "Function:\$name" -ErrorAction SilentlyContinue
        }
        foreach ($name in $script:savedEnvironment.Keys) {
            if ($null -eq $script:savedEnvironment[$name]) {
                Remove-Item "Env:\$name" -ErrorAction SilentlyContinue
            }
            else {
                [System.Environment]::SetEnvironmentVariable($name, $script:savedEnvironment[$name])
            }
        }
        Remove-Variable -Name TemplatePublishFeed, TemplatePublishCalls, TemplatePublishProbeStatus, TemplatePublishFeedReadHeaders, TemplatePublishBaseAddress -Scope Global -ErrorAction SilentlyContinue
    }

    It "reads the feed anonymously and keeps the publishing token for the push" {
        Invoke-PushStep

        $global:TemplatePublishFeedReadHeaders.Count | Should -Be 0 -Because "the feed is public; the token is only for the push"
        @($global:TemplatePublishCalls)[-1] | Should -Be $script:push
    }

    It "pushes a version the feed lacks without --skip-duplicate" {
        Invoke-PushStep

        @($global:TemplatePublishCalls) | Should -Be @($script:feedChecks + $script:push)
        $global:TemplatePublishFeed[$script:templateFile.ToLowerInvariant()] | Should -Be ([byte[]](1, 1, 1))
    }

    It "fails on a version the feed holds with different bytes and leaves the feed's package" {
        $global:TemplatePublishFeed[$script:templateFile.ToLowerInvariant()] = [byte[]](9, 9, 9)

        { Invoke-PushStep } | Should -Throw "*already holds $script:packageId 1.2.3-alpha.4 with different bytes*"
        @($global:TemplatePublishCalls) | Should -Be $script:feedChecks -Because "the step refuses before any push"
        $global:TemplatePublishFeed[$script:templateFile.ToLowerInvariant()] | Should -Be ([byte[]](9, 9, 9))
    }

    It "skips the push on a version the feed holds with identical bytes" {
        $global:TemplatePublishFeed[$script:templateFile.ToLowerInvariant()] = [byte[]](1, 1, 1)

        Invoke-PushStep
        @($global:TemplatePublishCalls) | Should -Be $script:feedChecks -Because "a rerun of the same build has nothing to push"
        $global:TemplatePublishFeed[$script:templateFile.ToLowerInvariant()] | Should -Be ([byte[]](1, 1, 1))
    }

    It "probes the same package URL when the feed advertises its package base without a trailing slash" {
        $global:TemplatePublishBaseAddress = "https://feed.test/flat"
        $global:TemplatePublishFeed[$script:templateFile.ToLowerInvariant()] = [byte[]](1, 1, 1)

        Invoke-PushStep
        @($global:TemplatePublishCalls) | Should -Be $script:feedChecks -Because "an identical rerun skips the push whichever form the feed advertises"
    }

    It "pushes nothing when the feed check answers HTTP 500" {
        $global:TemplatePublishProbeStatus = 500

        { Invoke-PushStep } | Should -Throw "*failed with HTTP 500*"
        @($global:TemplatePublishCalls) | Should -Be $script:feedChecks
        $global:TemplatePublishFeed.Count | Should -Be 0
    }
}

Describe "template caller workflows publish without signing (<CallerFile>)" -ForEach @(
    @{ CallerFile = "EdFi.Api.Minimal.Template.PostgreSQL.yml"; Kind = "minimal" }
    @{ CallerFile = "EdFi.Api.Minimal.Template.MsSql.yml"; Kind = "minimal" }
    @{ CallerFile = "EdFi.Api.Populated.Template.PostgreSQL.yml"; Kind = "populated" }
    @{ CallerFile = "EdFi.Api.Populated.Template.MsSql.yml"; Kind = "populated" }
) {
    BeforeAll {
        $script:callerContent = Get-Content -LiteralPath ([System.IO.Path]::GetFullPath(
                (Join-Path $PSScriptRoot "../../../.github/workflows/$CallerFile"))) -Raw
        $script:buildCall = Get-WorkflowJobBlock -Content $script:callerContent -JobName "build-$Kind-template"
        $script:publishCall = Get-WorkflowJobBlock -Content $script:callerContent -JobName "publish-$Kind-template"

        function script:Test-CallerCondition([string]$Expression, [hashtable]$Run) {
            return Test-WorkflowExpression -Expression $Expression -Run $Run
        }

        function script:Get-CallerCondition([string]$Job) {
            $condition = Get-WorkflowJobCondition $Job
            $condition | Should -Not -BeNullOrEmpty
            return $condition
        }
    }

    It "leaves release attachments to the reusable workflow's default and passes no signing secret" {
        $script:buildCall | Should -Not -Match 'attest_and_attach_release_assets:'
        $script:publishCall | Should -Not -Match 'attest_and_attach_release_assets:'
        $script:callerContent | Should -Not -Match $script:removedSigningTerms
    }

    It "leaves the environment to the reusable workflow and still builds pull requests" {
        # A job that calls a reusable workflow cannot set an environment; the called
        # publish-template-package job does.
        @($script:callerContent -split "`n" | Where-Object { $_ -match '^\s*environment:' }) | Should -BeNullOrEmpty
        $script:callerContent | Should -Match '(?m)^  pull_request:$'
        $script:buildCall.Contains("uses: ./.github/workflows/build-$Kind-template.yml") | Should -BeTrue
        $script:publishCall.Contains("uses: ./.github/workflows/build-$Kind-template.yml") | Should -BeTrue
        $script:callerContent | Should -Not -Match 'secrets: inherit'
    }

    It "passes the Azure publishing secrets only from the publishing call" {
        $script:buildCall.Contains("`n      publish_package: false`n") | Should -BeTrue
        $script:buildCall | Should -Not -BeLike "*AZURE_ARTIFACTS*"
        $script:publishCall.Contains("`n      publish_package: true`n") | Should -BeTrue
        $script:publishCall.Contains('AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN: ${{ secrets.AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN }}') | Should -BeTrue
        ([regex]::Matches($script:callerContent, 'secrets\.AZURE_ARTIFACTS_')).Count | Should -Be 1
        $script:callerContent | Should -Not -Match 'AZURE_ARTIFACTS_USER_NAME' -Because "only the release promotion reads the feed user name"
    }

    It "runs exactly the <Expected> call for <Case>" -ForEach @(
        @{ Case = "a pull request"; Expected = "build"; Run = @{ "github.event_name" = "pull_request"; "github.ref" = "refs/pull/1185/merge"; "github.ref_type" = "branch" } }
        @{ Case = "a pull request whose ref reads as main"; Expected = "build"; Run = @{ "github.event_name" = "pull_request"; "github.ref" = "refs/heads/main"; "github.ref_type" = "branch" } }
        @{ Case = "a manual run on a feature branch asking to publish"; Expected = "build"; Run = @{ "github.event_name" = "workflow_dispatch"; "github.ref" = "refs/heads/DMS-1647-1649"; "github.ref_type" = "branch"; "inputs.publish_package" = $true } }
        @{ Case = "a manual run on a branch whose ref reads as a version tag"; Expected = "build"; Run = @{ "github.event_name" = "workflow_dispatch"; "github.ref" = "refs/tags/v8.1.0"; "github.ref_type" = "branch"; "inputs.publish_package" = $true } }
        @{ Case = "a manual run on main with publishing off"; Expected = "build"; Run = @{ "github.event_name" = "workflow_dispatch"; "github.ref" = "refs/heads/main"; "github.ref_type" = "branch"; "inputs.publish_package" = $false } }
        @{ Case = "a manual run on main asking to publish"; Expected = "publish"; Run = @{ "github.event_name" = "workflow_dispatch"; "github.ref" = "refs/heads/main"; "github.ref_type" = "branch"; "inputs.publish_package" = $true } }
        @{ Case = "a manual run on a version tag asking to publish"; Expected = "publish"; Run = @{ "github.event_name" = "workflow_dispatch"; "github.ref" = "refs/tags/v8.1.0"; "github.ref_type" = "tag"; "inputs.publish_package" = $true } }
        @{ Case = "a push to main"; Expected = "publish"; Run = @{ "github.event_name" = "push"; "github.ref" = "refs/heads/main"; "github.ref_type" = "branch" } }
        @{ Case = "a version tag push"; Expected = "publish"; Run = @{ "github.event_name" = "push"; "github.ref" = "refs/tags/v8.1.0"; "github.ref_type" = "tag" } }
    ) {
        $Run["github.event.pull_request.head.repo.fork"] = $(if ($Run["github.event_name"] -eq "pull_request") { $false } else { $null })
        $Run["github.event.pull_request.draft"] = $(if ($Run["github.event_name"] -eq "pull_request") { $false } else { $null })
        $Run["github.repository_owner"] = "Ed-Fi-Alliance-OSS"

        Test-CallerCondition -Expression (Get-CallerCondition $script:buildCall) -Run $Run | Should -Be ($Expected -eq "build")
        Test-CallerCondition -Expression (Get-CallerCondition $script:publishCall) -Run $Run | Should -Be ($Expected -eq "publish")
    }

    It "runs neither call for <Case>" -ForEach @(
        @{ Case = "a draft pull request"; Run = @{ "github.event_name" = "pull_request"; "github.ref" = "refs/pull/1185/merge"; "github.ref_type" = "branch"; "github.event.pull_request.head.repo.fork" = $false; "github.event.pull_request.draft" = $true; "github.repository_owner" = "Ed-Fi-Alliance-OSS" } }
        @{ Case = "a fork pull request"; Run = @{ "github.event_name" = "pull_request"; "github.ref" = "refs/pull/1185/merge"; "github.ref_type" = "branch"; "github.event.pull_request.head.repo.fork" = $true; "github.event.pull_request.draft" = $false; "github.repository_owner" = "Ed-Fi-Alliance-OSS" } }
        @{ Case = "a fork syncing main"; Run = @{ "github.event_name" = "push"; "github.ref" = "refs/heads/main"; "github.ref_type" = "branch"; "github.repository_owner" = "someone-else" } }
    ) {
        Test-CallerCondition -Expression (Get-CallerCondition $script:buildCall) -Run $Run | Should -BeFalse
        Test-CallerCondition -Expression (Get-CallerCondition $script:publishCall) -Run $Run | Should -BeFalse
    }
}

Describe "the smoke test builds populated templates without the Azure publishing secrets" {
    It "passes no Azure Artifacts secret and never publishes" {
        $smokeContent = Get-Content -LiteralPath ([System.IO.Path]::GetFullPath(
                (Join-Path $PSScriptRoot "../../../.github/workflows/scheduled-smoke-test.yml"))) -Raw
        $smokeContent | Should -Not -BeLike "*AZURE_ARTIFACTS*"
        $smokeContent | Should -Not -Match 'secrets: inherit'
        $smokeContent | Should -Not -Match 'attest_and_attach_release_assets:'
        $smokeContent | Should -Match '(?m)^      publish_package: false$'
    }
}
