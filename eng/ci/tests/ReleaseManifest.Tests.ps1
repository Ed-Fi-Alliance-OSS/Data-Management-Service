# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# The release manifest is the one description of what a release produces. These cases pin the
# package, image, builder and asset sets to what the v8.1.0 release carried, so a package or asset
# added or dropped without updating the manifest fails here, and check that the expected version of
# each package is derived from the release source the way the promotion steps derive it. A last group
# reads the real workflows and fails when they and the manifest disagree in either direction: a leg,
# a published or promoted package, a retagged image or an attached asset the manifest lacks, or one
# the manifest lists that no workflow produces. That group finds its subjects rather than naming
# them: every workflow that runs on a release tag or a release event, every job that attaches a
# release asset or holds the feed token, and every package and image promotion in on-release.yml,
# so a new workflow, publishing job or promotion cannot sit outside the comparison. It also runs
# the steps that decide what the manifest records: the promotion steps, for the version each
# promotes and whether a template needs its attestation companion; the steps that create the
# pre-releases; and the steps that name the images the flip retags. The workflows are read from the
# repository the test file sits in, so a copy of the tree can be edited and tested without touching
# the real one.

BeforeDiscovery {
    # The 35 assets of the v8.1.0 release, with every publication switch on. Hard-coded on purpose:
    # the manifest is checked against a recorded fact, never against itself, and no case here
    # touches the network.
    $script:v810Assets = @(
        'core.sdk.6.1.0.intoto.jsonl'
        'core.sdk.intoto.jsonl'
        'EdFi.Api-SBOM.zip'
        'EdFi.Api.ConfigurationService-SBOM.zip'
        'EdFi.Api.DocumentCacheAdmin-SBOM.zip'
        'EdFi.Api.Minimal.Template.MsSql.5.2.0-SBOM.zip'
        'EdFi.Api.Minimal.Template.MsSql.6.1.0-SBOM.zip'
        'EdFi.Api.Minimal.Template.PostgreSql.5.2.0-SBOM.zip'
        'EdFi.Api.Minimal.Template.PostgreSql.6.1.0-SBOM.zip'
        'EdFi.Api.Populated.Template.MsSql.5.2.0-SBOM.zip'
        'EdFi.Api.Populated.Template.MsSql.6.1.0-SBOM.zip'
        'EdFi.Api.Populated.Template.PostgreSql.5.2.0-SBOM.zip'
        'EdFi.Api.Populated.Template.PostgreSql.6.1.0-SBOM.zip'
        'EdFi.Api.SchemaTools-SBOM.zip'
        'EdFi.Api.Sdk.Standard.5.2.0-SBOM.zip'
        'EdFi.Api.Sdk.Standard.6.1.0-SBOM.zip'
        'EdFi.Api.SecurityMetadataTools-SBOM.zip'
        'EdFi.Api.TestSdk.Standard.5.2.0-SBOM.zip'
        'EdFi.Api.TestSdk.Standard.6.1.0-SBOM.zip'
        'edfiApi.intoto.jsonl'
        'edfiApiConfig.intoto.jsonl'
        'edfiApiDocumentCacheAdmin.intoto.jsonl'
        'edfiApiSchemaTools.intoto.jsonl'
        'edfiApiSecurityMetadataTools.intoto.jsonl'
        'host-assembly-manifest.md'
        'minimal.template.6.1.0.intoto.jsonl'
        'minimal.template.intoto.jsonl'
        'minimal.template.mssql.6.1.0.intoto.jsonl'
        'minimal.template.mssql.intoto.jsonl'
        'populated.template.6.1.0.intoto.jsonl'
        'populated.template.intoto.jsonl'
        'populated.template.mssql.6.1.0.intoto.jsonl'
        'populated.template.mssql.intoto.jsonl'
        'test.sdk.6.1.0.intoto.jsonl'
        'test.sdk.intoto.jsonl'
    )

    $script:expectedPackages = [ordered]@{
        'EdFi.Api'                                      = @{ Kind = 'ReleaseVersion'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.ConfigurationService'                 = @{ Kind = 'ReleaseVersion'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.SchemaTools'                          = @{ Kind = 'ReleaseVersion'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.DocumentCacheAdmin'                   = @{ Kind = 'ReleaseVersion'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.SecurityMetadataTools'                = @{ Kind = 'SecurityMetadataTools'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.Plugins'                              = @{ Kind = 'Contract'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.CustomValidation'                     = @{ Kind = 'Contract'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.Identity'                             = @{ Kind = 'Contract'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.Secrets'                              = @{ Kind = 'Contract'; Producer = 'on-prerelease.yml' }
        'EdFi.Api.Sdk.Standard.5.2.0'                   = @{ Kind = 'Sdk'; Producer = 'Pkg EdFi.Api.Sdk.yml' }
        'EdFi.Api.Sdk.Standard.6.1.0'                   = @{ Kind = 'Sdk'; Producer = 'Pkg EdFi.Api.Sdk.yml' }
        'EdFi.Api.TestSdk.Standard.5.2.0'               = @{ Kind = 'Sdk'; Producer = 'Pkg EdFi.Api.TestSdk.yml' }
        'EdFi.Api.TestSdk.Standard.6.1.0'               = @{ Kind = 'Sdk'; Producer = 'Pkg EdFi.Api.TestSdk.yml' }
        'EdFi.Api.Minimal.Template.PostgreSql.5.2.0'    = @{ Kind = 'Template'; Producer = 'EdFi.Api.Minimal.Template.PostgreSQL.yml' }
        'EdFi.Api.Minimal.Template.PostgreSql.6.1.0'    = @{ Kind = 'Template'; Producer = 'EdFi.Api.Minimal.Template.PostgreSQL.yml' }
        'EdFi.Api.Minimal.Template.MsSql.5.2.0'         = @{ Kind = 'Template'; Producer = 'EdFi.Api.Minimal.Template.MsSql.yml' }
        'EdFi.Api.Minimal.Template.MsSql.6.1.0'         = @{ Kind = 'Template'; Producer = 'EdFi.Api.Minimal.Template.MsSql.yml' }
        'EdFi.Api.Populated.Template.PostgreSql.5.2.0'  = @{ Kind = 'Template'; Producer = 'EdFi.Api.Populated.Template.PostgreSQL.yml' }
        'EdFi.Api.Populated.Template.PostgreSql.6.1.0'  = @{ Kind = 'Template'; Producer = 'EdFi.Api.Populated.Template.PostgreSQL.yml' }
        'EdFi.Api.Populated.Template.MsSql.5.2.0'       = @{ Kind = 'Template'; Producer = 'EdFi.Api.Populated.Template.MsSql.yml' }
        'EdFi.Api.Populated.Template.MsSql.6.1.0'       = @{ Kind = 'Template'; Producer = 'EdFi.Api.Populated.Template.MsSql.yml' }
    }

    # How each producer workflow declares its Data Standard legs. Inline: the matrix include list sits
    # in the one job. Anchored: the first job defines the legs under a YAML anchor and the later job
    # reuses it, so the legs are read from where they are defined. Generated: a configure-matrix job
    # writes the legs as JSON and every calling job reads them through fromJSON. NameKey is the matrix
    # key, and the input of the reusable workflow, that carries the package id.
    $script:producers = @(
        @{ Workflow = 'Pkg EdFi.Api.Sdk.yml'; Shape = 'Inline'; Jobs = @('build-core-sdk'); NameKey = 'sdk_package_name'; Reusable = 'build-sdk-package.yml' }
        @{ Workflow = 'Pkg EdFi.Api.TestSdk.yml'; Shape = 'Inline'; Jobs = @('build-test-sdk'); NameKey = 'sdk_package_name'; Reusable = 'build-sdk-package.yml' }
        @{ Workflow = 'EdFi.Api.Minimal.Template.PostgreSQL.yml'; Shape = 'Anchored'; Jobs = @('build-minimal-template', 'publish-minimal-template'); NameKey = 'package_name'; Reusable = 'build-minimal-template.yml' }
        @{ Workflow = 'EdFi.Api.Minimal.Template.MsSql.yml'; Shape = 'Anchored'; Jobs = @('build-minimal-template', 'publish-minimal-template'); NameKey = 'package_name'; Reusable = 'build-minimal-template.yml' }
        @{ Workflow = 'EdFi.Api.Populated.Template.PostgreSQL.yml'; Shape = 'Generated'; Jobs = @('build-populated-template', 'publish-populated-template'); NameKey = 'package_name'; Reusable = 'build-populated-template.yml' }
        @{ Workflow = 'EdFi.Api.Populated.Template.MsSql.yml'; Shape = 'Generated'; Jobs = @('build-populated-template', 'publish-populated-template'); NameKey = 'package_name'; Reusable = 'build-populated-template.yml' }
    )

    $script:reusableWorkflows = @(
        @{ Reusable = 'build-sdk-package.yml'; NameKey = 'sdk_package_name' }
        @{ Reusable = 'build-minimal-template.yml'; NameKey = 'package_name' }
        @{ Reusable = 'build-populated-template.yml'; NameKey = 'package_name' }
    )
}

BeforeAll {
    # No -Force, for the reason package-helpers.psm1 gives.
    Import-Module (Join-Path $PSScriptRoot '../release-manifest.psm1')
    $script:repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
    $script:workflowRoot = Join-Path $script:repoRoot '.github/workflows'
    # No -Force, for the reason package-helpers.psm1 gives.
    Import-Module (Join-Path $PSScriptRoot 'WorkflowText.psm1') -ErrorAction Stop

    function Read-Workflow {
        param([Parameter(Mandatory)] [string] $Name)
        (Get-Content -LiteralPath (Join-Path $script:workflowRoot $Name) -Raw) -replace "`r`n", "`n"
    }

    # GitHub runs a workflow file with either extension.
    function Get-WorkflowFile {
        Get-ChildItem -Path (Join-Path $script:workflowRoot '*') -Include '*.yml', '*.yaml' -File
    }

    # A name that appears only in a comment is not something a workflow builds, so every reader below
    # works on text with the whole-line comments removed, or on a parsed script, which has none.
    function Get-YamlWithoutCommentLine {
        param([AllowEmptyString()] [string] $Text)
        (($Text -split '\r?\n') | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
    }

    # The legs of a matrix written out under 'include:' in a job, one object per '- key: "value"' item.
    function Get-StaticMatrixLeg {
        param([Parameter(Mandatory)] [string] $Job)
        $legs = [Collections.Generic.List[object]]::new()
        $inInclude = $false
        $current = $null
        foreach ($line in (Get-YamlWithoutCommentLine $Job) -split '\n') {
            if (-not $inInclude) {
                if ($line -cmatch '^        include:[ \t]*$') { $inInclude = $true }
                continue
            }
            if ($line -match '^\s*$') { continue }
            if ($line -cmatch '^          - (\w+):[ \t]*"([^"]*)"[ \t]*(?:#.*)?$') {
                $current = [ordered]@{ $Matches[1] = $Matches[2] }
                $legs.Add($current)
                continue
            }
            if ($null -ne $current -and $line -cmatch '^            (\w+):[ \t]*"([^"]*)"[ \t]*(?:#.*)?$') {
                $current[$Matches[1]] = $Matches[2]
                continue
            }
            if ($line -match '^ {10,}\S') { throw "A matrix leg line is not a quoted 'key: value' pair: $line" }
            break
        }
        return @($legs | ForEach-Object { [pscustomobject] $_ })
    }

    # The legs a configure-matrix job writes as the JSON array in its legs='[...]' shell variable.
    function Get-GeneratedMatrixLeg {
        param([Parameter(Mandatory)] [string] $Workflow, [string] $Id = 'configure-matrix')
        $found = @(
            foreach ($step in Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $Workflow -Id $Id)) {
                $run = Get-YamlWithoutCommentLine (Get-WorkflowStepRun -Step $step)
                $match = [regex]::Match($run, "(?s)\blegs='(\[.*?\])'")
                if ($match.Success) { $match.Groups[1].Value }
            }
        )
        if ($found.Count -ne 1) { throw "Expected one legs='[...]' array in job $Id and found $($found.Count)." }
        return @($found[0] | ConvertFrom-Json)
    }

    # A ${{ }} expression is not PowerShell, so each is swapped for a plain word that carries it as
    # hex, and swapped back in any text read from the parsed script.
    function ConvertTo-ParsableScript {
        param([AllowEmptyString()] [string] $Script)
        [regex]::Replace($Script, '\$\{\{(.*?)\}\}', {
                param($m)
                'GHAEXPR' + [BitConverter]::ToString([Text.Encoding]::UTF8.GetBytes($m.Groups[1].Value)).Replace('-', '') + 'END'
            })
    }

    function ConvertFrom-ParsableScript {
        param([AllowEmptyString()] [string] $Text)
        [regex]::Replace($Text, 'GHAEXPR([0-9A-F]*)END', {
                param($m)
                $hex = $m.Groups[1].Value
                $bytes = [byte[]] @(for ($i = 0; $i -lt $hex.Length; $i += 2) { [Convert]::ToByte($hex.Substring($i, 2), 16) })
                '${{' + [Text.Encoding]::UTF8.GetString($bytes) + '}}'
            })
    }

    # The parsed run script of each pwsh step of a job. Steps that run another shell are skipped.
    function Get-WorkflowPowerShellAst {
        param([Parameter(Mandatory)] [string] $Workflow, [Parameter(Mandatory)] [string] $Job)
        foreach ($step in Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $Workflow -Id $Job)) {
            if ($step -cnotmatch '(?m)^        shell: pwsh[ \t]*$') { continue }
            $run = Get-WorkflowStepRun -Step $step
            if ($run) { Get-PowerShellScriptAst -Script (ConvertTo-ParsableScript $run) }
        }
    }

    function Get-ConstantString {
        param($Expression, [string] $Describe)
        if ($Expression -is [Management.Automation.Language.PipelineAst]) { $Expression = $Expression.GetPureExpression() }
        if ($Expression -isnot [Management.Automation.Language.StringConstantExpressionAst]) {
            throw "$Describe is not a constant string, so it cannot be compared with the manifest: $($Expression.Extent.Text)"
        }
        return $Expression.Value
    }

    # The package each Invoke-Promote and Invoke-ContractPromotion call in a script promotes: the
    # -PackageName argument of the contract call, and the PackageName entry of the hashtable the
    # Invoke-Promote call splats.
    function Get-PromotedPackageName {
        param([Parameter(Mandatory)] [Management.Automation.Language.Ast] $Ast)
        foreach ($call in Get-PowerShellCommand -Ast $Ast -Name 'Invoke-ContractPromotion') {
            $argument = (Get-PowerShellCommandArgument -Command $call)['PackageName']
            Get-ConstantString -Expression $argument -Describe 'The -PackageName of Invoke-ContractPromotion'
        }
        foreach ($call in Get-PowerShellCommand -Ast $Ast -Name 'Invoke-Promote') {
            $splat = $call.CommandElements | Where-Object { $_ -is [Management.Automation.Language.VariableExpressionAst] -and $_.Splatted }
            if (@($splat).Count -ne 1) { throw "Invoke-Promote is not called with one splatted hashtable: $($call.Extent.Text)" }
            $variable = @($splat)[0].VariablePath.UserPath
            $table = $Ast.Find({
                    param($node)
                    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
                    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
                    $node.Left.VariablePath.UserPath -ceq $variable -and
                    $node.Right.Expression -is [Management.Automation.Language.HashtableAst]
                }, $true)
            if ($null -eq $table) { throw "No hashtable is assigned to `$$variable before Invoke-Promote splats it." }
            $pair = $table.Right.Expression.KeyValuePairs | Where-Object { $_.Item1.Extent.Text -ceq 'PackageName' }
            Get-ConstantString -Expression @($pair)[0].Item2 -Describe 'The PackageName of Invoke-Promote'
        }
    }

    # The values of the top-level env: block, so an asset name written as ${{ env.NAME }} can be
    # resolved to the string the run uploads.
    function Get-WorkflowEnvValue {
        param([Parameter(Mandatory)] [string] $Workflow)
        $values = @{}
        $inEnv = $false
        foreach ($line in (Get-YamlWithoutCommentLine $Workflow) -split '\n') {
            if ($line -cmatch '^env:[ \t]*$') { $inEnv = $true; continue }
            if (-not $inEnv) { continue }
            if ($line -match '^\S') { break }
            if ($line -cmatch '^  (\w+):[ \t]*"?([^"#]*?)"?[ \t]*(?:#.*)?$') { $values[$Matches[1]] = $Matches[2] }
        }
        return $values
    }

    # The name of each release asset a job attaches, by either way the workflows do it: a
    # Publish-ReleaseAsset call, or an $...UploadName variable that names the asset in an upload.
    function Get-AttachedAssetName {
        param([Parameter(Mandatory)] [string] $Workflow, [Parameter(Mandatory)] [string] $Job)
        $workflowEnv = Get-WorkflowEnvValue -Workflow $Workflow
        foreach ($ast in Get-WorkflowPowerShellAst -Workflow $Workflow -Job $Job) {
            foreach ($call in Get-PowerShellCommand -Ast $ast -Name 'Publish-ReleaseAsset') {
                $list = (Get-PowerShellCommandArgument -Command $call)['Asset']
                foreach ($asset in ConvertTo-ReleaseAssetText -List $list) { ($asset -split '\|')[0] }
            }
            $uploads = @(Get-PowerShellCommand -Ast $ast -Name 'Invoke-RestMethod' | ForEach-Object { $_.Extent.Text })
            $assignments = $ast.FindAll({
                    param($node)
                    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
                    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
                    $node.Left.VariablePath.UserPath -match 'UploadName$'
                }, $true)
            foreach ($assignment in $assignments) {
                $text = ConvertFrom-ParsableScript $assignment.Right.Extent.Text
                $name = [regex]::Replace($text, '\$\{\{ env\.(\w+) \}\}', {
                        param($m)
                        if (-not $workflowEnv.ContainsKey($m.Groups[1].Value)) { throw "env.$($m.Groups[1].Value) is not set at the top of the workflow." }
                        $workflowEnv[$m.Groups[1].Value]
                    })
                if ($name -cnotmatch '^"([^"$]*)"$') { throw "The upload name is not a constant once env values are resolved: $text" }
                $variable = $assignment.Left.VariablePath.UserPath
                if (@($uploads | Where-Object { $_.Contains("name=`$(`$$variable)") }).Count -eq 0) {
                    throw "`$$variable is assigned but no Invoke-RestMethod upload uses it as the asset name."
                }
                $Matches[1]
            }
        }
    }

    # Every way a workflow here attaches a release asset. A job that matches is one that uploads.
    $script:uploadMarker = 'Publish-ReleaseAsset|upload_url|uploads\.github\.com|gh release upload|action-gh-release|UploadName'

    # The id of every job under jobs:.
    function Get-WorkflowJobId {
        param([Parameter(Mandatory)] [string] $Workflow)
        $jobs = [regex]::Match((Get-YamlWithoutCommentLine $Workflow), '(?ms)^jobs:[ \t]*\n(.*)').Groups[1].Value
        @([regex]::Matches($jobs, '(?m)^  ([A-Za-z0-9_-]+):[ \t]*$') | ForEach-Object { $_.Groups[1].Value })
    }

    # The events of a workflow's on: block, each with the filter lists under it, such as tags,
    # branches and types, written as a block list or a flow list. An event with no filter maps to
    # an empty table.
    function Get-WorkflowTrigger {
        param([Parameter(Mandatory)] [string] $Workflow)
        $text = Get-YamlWithoutCommentLine $Workflow
        $events = [ordered]@{}
        $inline = [regex]::Match($text, '(?m)^on:[ \t]*([^\s#].*?)[ \t]*$')
        if ($inline.Success) {
            foreach ($name in $inline.Groups[1].Value.Trim('[', ']') -split ',') {
                if ($name.Trim()) { $events[$name.Trim()] = @{} }
            }
            return $events
        }
        $block = [regex]::Match($text, '(?ms)^on:[ \t]*\n(.*?)(?=^\S|\z)').Groups[1].Value
        $eventName = $null
        $key = $null
        foreach ($line in $block -split '\n') {
            if ($line -cmatch '^  ([\w-]+):') {
                $eventName = $Matches[1]
                $events[$eventName] = @{}
                $key = $null
                continue
            }
            if ($null -eq $eventName) { continue }
            if ($line -cmatch '^    ([\w-]+):[ \t]*(.*?)[ \t]*$') {
                $key = $Matches[1]
                $events[$eventName][$key] = [Collections.Generic.List[string]]::new()
                if ($Matches[2] -match '^\[(.*)\]$') {
                    foreach ($value in $Matches[1] -split ',') { if ($value.Trim()) { $events[$eventName][$key].Add($value.Trim().Trim('"', "'")) } }
                }
                continue
            }
            if ($null -ne $key -and $line -cmatch '^      - [ \t]*(.+?)[ \t]*$') { $events[$eventName][$key].Add($Matches[1].Trim('"', "'")) }
        }
        return $events
    }

    # Whether a ref matches a GitHub filter pattern: * matches within a path segment, ** across
    # them, ? and + quantify the character before them, and [] is a character class.
    function Test-FilterPattern {
        param([Parameter(Mandatory)] [string] $Pattern, [Parameter(Mandatory)] [string] $Ref)
        $regex = [Text.StringBuilder]::new('^')
        for ($i = 0; $i -lt $Pattern.Length; $i++) {
            $c = $Pattern[$i]
            if ($c -eq '*') {
                if ($i + 1 -lt $Pattern.Length -and $Pattern[$i + 1] -eq '*') { [void] $regex.Append('.*'); $i++ } else { [void] $regex.Append('[^/]*') }
            }
            elseif ($c -in '?', '+') { [void] $regex.Append($c) }
            elseif ($c -eq '[') {
                $end = $Pattern.IndexOf(']', $i)
                if ($end -lt 0) { throw "Unclosed character class in filter pattern $Pattern" }
                [void] $regex.Append($Pattern.Substring($i, $end - $i + 1))
                $i = $end
            }
            else { [void] $regex.Append([regex]::Escape([string] $c)) }
        }
        return $Ref -cmatch ($regex.ToString() + '$')
    }

    # Whether a push trigger, read by Get-WorkflowTrigger, runs for a pushed tag: a tag filter must
    # match it and no tags-ignore pattern may; a push filtered only by branches never runs for a tag;
    # an unfiltered push runs for every tag.
    function Test-PushRunsForTag {
        param([Parameter(Mandatory)] [hashtable] $Push, [Parameter(Mandatory)] [string] $Tag)
        if ($Push.ContainsKey('tags') -or $Push.ContainsKey('tags-ignore')) {
            $tags = @($Push['tags'] | Where-Object { $_ })
            $included = -not $Push.ContainsKey('tags') -or @($tags | Where-Object { -not $_.StartsWith('!') -and (Test-FilterPattern $_ $Tag) }).Count -gt 0
            $negated = @($tags | Where-Object { $_.StartsWith('!') -and (Test-FilterPattern $_.Substring(1) $Tag) }).Count -gt 0
            $ignored = @($Push['tags-ignore'] | Where-Object { $_ -and (Test-FilterPattern $_ $Tag) }).Count -gt 0
            return $included -and -not $negated -and -not $ignored
        }
        return -not ($Push.ContainsKey('branches') -or $Push.ContainsKey('branches-ignore'))
    }

    # A scratch release source holding only the files the version functions read, each declaring a
    # different version so a function pointed at the wrong file gives itself away.
    function New-ReleaseSource {
        [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '', Justification = 'Writes only the disposable Pester TestDrive fixture.')]
        param(
            [Parameter(Mandatory)] [string] $Root,
            [string] $Plugins = '1.1.0',
            [string] $CustomValidation = '1.2.0',
            [string] $Identity = '1.3.0',
            [string] $Secrets = '1.4.0',
            [string] $ToolPatch = '2'
        )

        $files = @{
            'src/plugins/Directory.Build.props' = "<Project><PropertyGroup><VersionPrefix>$Plugins</VersionPrefix></PropertyGroup></Project>"
            'src/dms/core/EdFi.DataManagementService.CustomValidation/EdFi.DataManagementService.CustomValidation.csproj' = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><VersionPrefix>$CustomValidation</VersionPrefix></PropertyGroup></Project>"
            'src/dms/core/EdFi.DataManagementService.Identity/EdFi.DataManagementService.Identity.csproj' = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><VersionPrefix>$Identity</VersionPrefix></PropertyGroup></Project>"
            'src/config/contracts/EdFi.DmsConfigurationService.Secrets/EdFi.DmsConfigurationService.Secrets.csproj' = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><Version>$Secrets</Version></PropertyGroup></Project>"
            'src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/EdFi.DmsConfigurationService.SecurityMetadataTools.csproj' = "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><SecurityMetadataToolsPatchVersion>$ToolPatch</SecurityMetadataToolsPatchVersion></PropertyGroup></Project>"
        }
        foreach ($relative in $files.Keys) {
            $path = Join-Path $Root $relative
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
            Set-Content -LiteralPath $path -Value $files[$relative]
        }
    }
}

Describe 'Get-ReleaseManifest' {
    BeforeAll {
        $script:manifest = Get-ReleaseManifest
    }

    Context 'packages' {
        It 'lists exactly the 21 packages a release produces' -ForEach @(@{ Expected = $script:expectedPackages }) {
            $script:manifest.Packages | Should -HaveCount 21
            @($script:manifest.Packages.Name | Sort-Object) | Should -Be @($Expected.Keys | Sort-Object)
        }

        It 'lists no package twice' {
            @($script:manifest.Packages.Name | Select-Object -Unique) | Should -HaveCount 21
        }

        It 'gives <Name> the Kind <Kind> and the producer <Producer>' -ForEach @(
            $script:expectedPackages.GetEnumerator() | ForEach-Object { @{ Name = $_.Key; Kind = $_.Value.Kind; Producer = $_.Value.Producer } }
        ) {
            $entry = $script:manifest.Packages | Where-Object Name -ceq $Name
            $entry.Kind | Should -BeExactly $Kind
            $entry.Producer | Should -BeExactly $Producer
        }

        It 'uses only the five known Kind values' {
            @($script:manifest.Packages.Kind | Select-Object -Unique | Sort-Object) |
                Should -Be @('Contract', 'ReleaseVersion', 'Sdk', 'SecurityMetadataTools', 'Template')
        }

        It 'counts the packages of each Kind' {
            ($script:manifest.Packages | Where-Object Kind -eq 'ReleaseVersion') | Should -HaveCount 4
            ($script:manifest.Packages | Where-Object Kind -eq 'SecurityMetadataTools') | Should -HaveCount 1
            ($script:manifest.Packages | Where-Object Kind -eq 'Contract') | Should -HaveCount 4
            ($script:manifest.Packages | Where-Object Kind -eq 'Sdk') | Should -HaveCount 4
            ($script:manifest.Packages | Where-Object Kind -eq 'Template') | Should -HaveCount 8
        }

        It 'gives the four contract packages no SBOM and no provenance' {
            foreach ($entry in $script:manifest.Packages | Where-Object Kind -eq 'Contract') {
                $entry.Sbom | Should -BeNullOrEmpty
                $entry.Provenance | Should -BeNullOrEmpty
            }
        }

        It 'returns fresh objects each call, so a caller cannot change another caller''s manifest' {
            $first = Get-ReleaseManifest
            $first.Packages[0].Name = 'Changed'
            $first.Images[0].Repository = 'changed/image'
            $first.Builders[0].Workflow = 'changed.yml'
            $second = Get-ReleaseManifest
            $second.Packages[0].Name | Should -BeExactly 'EdFi.Api'
            $second.Images[0].Repository | Should -BeExactly 'edfialliance/ed-fi-api'
            $second.Builders[0].Workflow | Should -Not -BeExactly 'changed.yml'
        }
    }

    Context 'assets' {
        It 'reproduces the 35 asset names of the v8.1.0 release' -ForEach @(@{ Expected = $script:v810Assets }) {
            $assets = @(
                $script:manifest.Packages | ForEach-Object { $_.Sbom; $_.Provenance } | Where-Object { $_ }
                $script:manifest.ExtraAssets
            )
            $assets | Should -HaveCount 35
            @($assets | Sort-Object) | Should -Be @($Expected | Sort-Object)
        }

        It 'names host-assembly-manifest.md as the one extra asset' {
            @($script:manifest.ExtraAssets) | Should -Be @('host-assembly-manifest.md')
        }

        It 'gives every non-contract package one SBOM and one provenance file, each unique' {
            $withAssets = @($script:manifest.Packages | Where-Object Kind -ne 'Contract')
            $withAssets | Should -HaveCount 17
            foreach ($entry in $withAssets) {
                $entry.Sbom | Should -Match '-SBOM\.zip$'
                $entry.Provenance | Should -Match '\.intoto\.jsonl$'
            }
            @($withAssets.Provenance | Select-Object -Unique) | Should -HaveCount 17
        }
    }

    Context 'template attestation and the first-publication hold' {
        It 'gives every package entry exactly the documented properties' {
            foreach ($entry in $script:manifest.Packages) {
                ($entry.PSObject.Properties.Name -join ',') |
                    Should -BeExactly 'Name,Kind,Producer,Sbom,Provenance,DataStandardVersion,AttestationCompanion,PublicationHold'
            }
        }

        It 'requires an attestation companion of each SQL Server template and allows one for each PostgreSQL template' {
            $templates = @($script:manifest.Packages | Where-Object Kind -eq 'Template')
            foreach ($entry in $templates | Where-Object Name -like '*.PostgreSql.*') {
                $entry.AttestationCompanion | Should -BeExactly 'Optional'
            }
            foreach ($entry in $templates | Where-Object Name -like '*.MsSql.*') {
                $entry.AttestationCompanion | Should -BeExactly 'Required'
            }
        }

        It 'gives no non-template package an attestation companion' {
            foreach ($entry in $script:manifest.Packages | Where-Object Kind -ne 'Template') {
                $entry.AttestationCompanion | Should -BeExactly 'None'
            }
        }

        It 'holds exactly the four SQL Server templates, and so exactly their eight assets, behind the two variables' {
            $held = @($script:manifest.Packages | Where-Object { @($_.PublicationHold).Count -gt 0 })
            @($held.Name | Sort-Object) | Should -Be @(
                'EdFi.Api.Minimal.Template.MsSql.5.2.0'
                'EdFi.Api.Minimal.Template.MsSql.6.1.0'
                'EdFi.Api.Populated.Template.MsSql.5.2.0'
                'EdFi.Api.Populated.Template.MsSql.6.1.0'
            )
            foreach ($entry in $held) {
                @($entry.PublicationHold) | Should -Be @('MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED', 'TEMPLATE_ATTESTATION_SIGNING_ENABLED')
            }
            @($held | ForEach-Object { $_.Sbom; $_.Provenance } | Where-Object { $_ }) | Should -HaveCount 8
        }

        It 'gives every other package an empty hold' {
            foreach ($entry in $script:manifest.Packages | Where-Object { $_.Name -notlike '*.Template.MsSql.*' }) {
                @($entry.PublicationHold) | Should -HaveCount 0
            }
        }
    }

    Context 'images' {
        It 'lists the DMS and Configuration Service images with their prerelease prefixes' {
            $script:manifest.Images | Should -HaveCount 2
            $dms = $script:manifest.Images | Where-Object Name -eq 'Dms'
            $dms.Repository | Should -BeExactly 'edfialliance/ed-fi-api'
            $dms.PrereleasePrefix | Should -BeExactly 'dms-pre-'
            $cs = $script:manifest.Images | Where-Object Name -eq 'ConfigurationService'
            $cs.Repository | Should -BeExactly 'edfialliance/ed-fi-api-configuration-service'
            $cs.PrereleasePrefix | Should -BeExactly 'cs-pre-'
        }

        It 'lets a caller override the DMS repository, as vars.IMAGE_NAME does in on-release.yml' {
            $overridden = Get-ReleaseManifest -DmsImageRepository 'myorg/my-api'
            ($overridden.Images | Where-Object Name -eq 'Dms').Repository | Should -BeExactly 'myorg/my-api'
            ($overridden.Images | Where-Object Name -eq 'ConfigurationService').Repository | Should -BeExactly 'edfialliance/ed-fi-api-configuration-service'
        }
    }

    Context 'builder workflows' {
        It 'lists the ten builders of a release' {
            $script:manifest.Builders | Should -HaveCount 10
            @($script:manifest.Builders | ForEach-Object { "$($_.Workflow)|$($_.Event)|$($_.RefFormat)" } | Sort-Object) | Should -Be @(
                'EdFi.Api.Minimal.Template.MsSql.yml|push|v{0}'
                'EdFi.Api.Minimal.Template.PostgreSQL.yml|push|v{0}'
                'EdFi.Api.Populated.Template.MsSql.yml|push|v{0}'
                'EdFi.Api.Populated.Template.PostgreSQL.yml|push|v{0}'
                'on-config-merge-or-tag.yml|push|v{0}'
                'on-dms-merge-or-tag.yml|push|v{0}'
                'on-prerelease.yml|release|cs-pre-{0}'
                'on-prerelease.yml|release|dms-pre-{0}'
                'Pkg EdFi.Api.Sdk.yml|push|v{0}'
                'Pkg EdFi.Api.TestSdk.yml|push|v{0}'
            )
        }

        It 'does not list the dispatch-only SecurityMetadataTools workflow' {
            $script:manifest.Builders.Workflow | Should -Not -Contain 'Pkg EdFi.Api.SecurityMetadataTools.yml'
        }

        It 'names, for every package, a producer that is a builder workflow' {
            foreach ($entry in $script:manifest.Packages) {
                $script:manifest.Builders.Workflow | Should -Contain $entry.Producer
            }
        }

        It 'names workflow files that exist in the repository' {
            foreach ($builder in $script:manifest.Builders) {
                Join-Path $script:repoRoot ".github/workflows/$($builder.Workflow)" | Should -Exist
            }
        }
    }
}

Describe 'Get-ReleasePackageVersion' {
    BeforeAll {
        $script:manifest = Get-ReleaseManifest
        function Get-Entry {
            param([string] $Name)
            $script:manifest.Packages | Where-Object Name -ceq $Name
        }
    }

    BeforeEach {
        $script:source = Join-Path $TestDrive "source-$([guid]::NewGuid().ToString('N'))"
        New-ReleaseSource -Root $script:source
    }

    It 'derives the release version for <Name>' -ForEach @(
        @{ Name = 'EdFi.Api' }
        @{ Name = 'EdFi.Api.ConfigurationService' }
        @{ Name = 'EdFi.Api.SchemaTools' }
        @{ Name = 'EdFi.Api.DocumentCacheAdmin' }
        @{ Name = 'EdFi.Api.Sdk.Standard.6.1.0' }
        @{ Name = 'EdFi.Api.TestSdk.Standard.5.2.0' }
        @{ Name = 'EdFi.Api.Minimal.Template.MsSql.5.2.0' }
        @{ Name = 'EdFi.Api.Populated.Template.PostgreSql.6.1.0' }
    ) {
        Get-ReleasePackageVersion -Package (Get-Entry $Name) -ReleaseVersion '8.1.0' -SourceRoot $script:source |
            Should -BeExactly '8.1.0'
    }

    It 'derives the Security Metadata Tools version from the release version and the committed patch' {
        Get-ReleasePackageVersion -Package (Get-Entry 'EdFi.Api.SecurityMetadataTools') -ReleaseVersion '8.1.0' -SourceRoot $script:source |
            Should -BeExactly '8.1.2'
    }

    It 'derives the <Name> version from its own declared version, not from the release' -ForEach @(
        @{ Name = 'EdFi.Api.Plugins'; Expected = '1.1.0' }
        @{ Name = 'EdFi.Api.CustomValidation'; Expected = '1.2.0' }
        @{ Name = 'EdFi.Api.Identity'; Expected = '1.3.0' }
        @{ Name = 'EdFi.Api.Secrets'; Expected = '1.4.0' }
    ) {
        Get-ReleasePackageVersion -Package (Get-Entry $Name) -ReleaseVersion '8.1.0' -SourceRoot $script:source |
            Should -BeExactly $Expected
    }

    It 'gives a different <Name> version when the declared contract version changes' -ForEach @(
        @{ Name = 'EdFi.Api.Plugins'; Parameter = 'Plugins' }
        @{ Name = 'EdFi.Api.CustomValidation'; Parameter = 'CustomValidation' }
        @{ Name = 'EdFi.Api.Identity'; Parameter = 'Identity' }
        @{ Name = 'EdFi.Api.Secrets'; Parameter = 'Secrets' }
    ) {
        $before = Get-ReleasePackageVersion -Package (Get-Entry $Name) -ReleaseVersion '8.1.0' -SourceRoot $script:source
        $changed = Join-Path $TestDrive "changed-$([guid]::NewGuid().ToString('N'))"
        $override = @{ Root = $changed; $Parameter = '9.9.9' }
        New-ReleaseSource @override
        $after = Get-ReleasePackageVersion -Package (Get-Entry $Name) -ReleaseVersion '8.1.0' -SourceRoot $changed
        $after | Should -BeExactly '9.9.9'
        $after | Should -Not -BeExactly $before
    }

    It 'leaves a contract version alone when a different contract changes' {
        $changed = Join-Path $TestDrive "other-$([guid]::NewGuid().ToString('N'))"
        New-ReleaseSource -Root $changed -Identity '9.9.9'
        Get-ReleasePackageVersion -Package (Get-Entry 'EdFi.Api.Plugins') -ReleaseVersion '8.1.0' -SourceRoot $changed |
            Should -BeExactly '1.1.0'
    }

    It 'gives a different Security Metadata Tools version when the committed patch changes' {
        $changed = Join-Path $TestDrive "patch-$([guid]::NewGuid().ToString('N'))"
        New-ReleaseSource -Root $changed -ToolPatch '5'
        Get-ReleasePackageVersion -Package (Get-Entry 'EdFi.Api.SecurityMetadataTools') -ReleaseVersion '8.1.0' -SourceRoot $changed |
            Should -BeExactly '8.1.5'
    }

    It 'fails, naming the missing file, when the release source lacks a contract' {
        $empty = Join-Path $TestDrive 'empty-source'
        New-Item -ItemType Directory -Force -Path $empty | Out-Null
        { Get-ReleasePackageVersion -Package (Get-Entry 'EdFi.Api.Identity') -ReleaseVersion '8.1.0' -SourceRoot $empty } |
            Should -Throw '*identity contract*does not exist*'
    }

    It 'rejects a release version that is not a semantic version' {
        { Get-ReleasePackageVersion -Package (Get-Entry 'EdFi.Api') -ReleaseVersion 'v8.1.0' -SourceRoot $script:source } |
            Should -Throw
    }

    It 'reads every package version from the real repository source' {
        foreach ($entry in $script:manifest.Packages) {
            { Get-ReleasePackageVersion -Package $entry -ReleaseVersion '8.1.0' -SourceRoot $script:repoRoot } |
                Should -Not -Throw -Because "the manifest must name a source file that exists for $($entry.Name)"
        }
    }
}

Describe 'The manifest and the workflows' {
    BeforeAll {
        $script:manifest = Get-ReleaseManifest
        # Get-VersionNumber writes the version outputs the pre-release steps read. No -Force, for
        # the reason package-helpers.psm1 gives.
        Import-Module (Join-Path $script:repoRoot 'package-helpers.psm1')

        # The workflows that run on a release tag or a release event and are not builders, each
        # with the reason. Any other such workflow must be one of the manifest's builders.
        $script:notBuilders = [ordered]@{
            'on-release.yml'          = 'the flip itself: it promotes what the builders staged'
            'copilot-setup-steps.yml' = 'its push trigger has no branch filter, so it runs on a tag push, and it publishes nothing'
        }

        # The jobs of a workflow that attach a release asset.
        function Get-UploadingJob {
            param([Parameter(Mandatory)] [string] $Workflow)
            foreach ($id in Get-WorkflowJobId -Workflow $Workflow) {
                if ((Get-YamlWithoutCommentLine (Get-WorkflowJobText -Workflow $Workflow -Id $id)) -match $script:uploadMarker) { $id }
            }
        }

        # The job of a producer workflow that hands its reusable build the feed token: the one
        # whose run publishes.
        function Get-PublishingJob {
            param([Parameter(Mandatory)] [string] $Workflow)
            foreach ($id in Get-WorkflowJobId -Workflow $Workflow) {
                $job = Get-WorkflowJobText -Workflow $Workflow -Id $id
                if ($job -match '(?m)^      AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN: \$\{\{ secrets\.AZURE_ARTIFACTS_PERSONAL_ACCESS_TOKEN \}\}[ \t]*$') { $job }
            }
        }

        # Runs a template promotion step in a child process, with the feed answering the probe for
        # the attestation companion with ProbeStatus and Invoke-Promote recording what it would
        # promote.
        function Invoke-TemplatePromotion {
            param([string] $Script, [string] $Engine, [int] $ProbeStatus)
            $id = [guid]::NewGuid().ToString('N')
            $capture = Join-Path $TestDrive "template-$id.txt"
            $step = Join-Path $TestDrive "template-$id.ps1"
            $driver = Join-Path $TestDrive "template-$id-driver.ps1"
            Set-Content -LiteralPath $capture -Value $null
            Set-Content -LiteralPath $step -Value $Script
            Set-Content -LiteralPath $driver -Value @"
`$ErrorActionPreference = 'Stop'
`$env:RELEASE_REF = 'v8.1.0'
`$env:DATABASE_ENGINE = '$Engine'
`$env:ARTIFACTS_USERNAME = 'user'
`$env:ARTIFACTS_API_KEY = 'key'
function Save-Probe { param(`$Uri, `$Method, `$Credential, [switch] `$SkipHttpErrorCheck) [pscustomobject]@{ StatusCode = $ProbeStatus } }
function Save-Promote { param(`$PackagesURL, `$Username, `$ViewId, `$ReleaseRef, `$Password, `$PackageName, `$Version) Add-Content -LiteralPath '$capture' -Value `$PackageName }
Set-Alias -Name Invoke-WebRequest -Value Save-Probe -Scope Global
Set-Alias -Name Invoke-Promote -Value Save-Promote -Scope Global
Set-Location -LiteralPath '$($script:repoRoot)'
& { . '$step' }
"@
            & pwsh -NoProfile -File $driver *> $null
            $exitCode = $LASTEXITCODE
            return @{ ExitCode = $exitCode; Promoted = @(Get-Content -LiteralPath $capture | Where-Object { $_ }) }
        }

        function Get-ManifestLeg {
            param([string] $Producer)
            @($script:manifest.Packages | Where-Object Producer -ceq $Producer |
                    ForEach-Object { "$($_.Name)|$($_.DataStandardVersion)|$($_.Provenance)|$($_.Sbom)" } | Sort-Object)
        }
    }

    Context 'the readers ignore comments' {
        It 'reads no matrix leg from a commented-out include entry' {
            $job = @'
  build:
    strategy:
      matrix:
        include:
          - standard_version: "5.2.0"
            package_name: "Real.Package.5.2.0"
          # - standard_version: "9.9.9"
          #   package_name: "Commented.Package.9.9.9"
            provenance_file: "real.intoto.jsonl" # trailing comment
'@
            $legs = @(Get-StaticMatrixLeg -Job $job)
            $legs | Should -HaveCount 1
            $legs[0].package_name | Should -BeExactly 'Real.Package.5.2.0'
            $legs[0].provenance_file | Should -BeExactly 'real.intoto.jsonl'
        }

        It 'reads no generated leg from a commented-out legs array' {
            $workflow = @'
jobs:
  configure-matrix:
    steps:
      - name: Select
        shell: bash
        run: |
          # legs='[{"package_name":"Commented.Package"}]'
          legs='[
            {"standard_version":"5.2.0","package_name":"Real.Package","provenance_file":"real.intoto.jsonl"}
          ]'
'@
            $legs = @(Get-GeneratedMatrixLeg -Workflow $workflow)
            $legs | Should -HaveCount 1
            $legs[0].package_name | Should -BeExactly 'Real.Package'
        }

        It 'reads no promoted package from a comment, and reads the splatted and the named forms' {
            $ast = Get-PowerShellScriptAst -Script @'
# Invoke-ContractPromotion -PackageName "Commented.Package"
$arguments = @{
  PackageName = "Splatted.Package"
}
Invoke-Promote @arguments
Invoke-ContractPromotion `
  -PackageName "Named.Package" `
  -Version 1
'@
            @(Get-PromotedPackageName -Ast $ast | Sort-Object) | Should -Be @('Named.Package', 'Splatted.Package')
        }

        It 'reads no attached asset from a comment' {
            $workflow = @'
env:
  PACKAGE_NAME: "Real.Package"
jobs:
  attach:
    steps:
      - name: Attach
        shell: pwsh
        run: |
          # $commentedUploadName = "Commented-SBOM.zip"
          $sbomUploadName = "${{ env.PACKAGE_NAME }}-SBOM.zip"
          Invoke-RestMethod -Method POST -Uri "$($uploadUrl)?name=$($sbomUploadName)" -InFile $sbomUploadName
'@
            @(Get-AttachedAssetName -Workflow $workflow -Job 'attach') | Should -Be @('Real.Package-SBOM.zip')
        }

        It 'finds an uploading job by any of the upload forms, and not by a comment' {
            $workflow = @'
jobs:
  attach-by-cli:
    steps:
      - name: Attach
        shell: bash
        run: |
          gh release upload "$TAG" extra.zip
  commented:
    steps:
      - name: Nothing
        shell: bash
        run: |
          # gh release upload "$TAG" extra.zip
          echo done
'@
            @(Get-UploadingJob -Workflow $workflow) | Should -Be @('attach-by-cli')
        }

        It 'reads the triggers in block and flow form, and not from a comment' {
            $events = Get-WorkflowTrigger -Workflow @'
on:
  push:
    tags: ["v*.*.*", "x-*"]
    # branches: [main]
  release:
    types:
      - prereleased
  workflow_dispatch:
jobs: {}
'@
            @($events.Keys) | Should -Be @('push', 'release', 'workflow_dispatch')
            @($events.push.Keys) | Should -Be @('tags')
            @($events.push.tags) | Should -Be @('v*.*.*', 'x-*')
            @($events.release.types) | Should -Be @('prereleased')
            @((Get-WorkflowTrigger -Workflow "on: [push, release]`njobs: {}").Keys) | Should -Be @('push', 'release')
        }

        It 'decides whether a push runs for the tag <Tag>: <Runs>' -ForEach @(
            @{ Push = @{ tags = @('v*.*.*') }; Tag = 'v8.1.0'; Runs = $true }
            @{ Push = @{ tags = @('v*.*.*') }; Tag = 'dms-pre-8.1.0'; Runs = $false }
            @{ Push = @{ tags = @('release-*') }; Tag = 'v8.1.0'; Runs = $false }
            @{ Push = @{ tags = @('v[0-9]+.*') }; Tag = 'v8.1.0'; Runs = $true }
            @{ Push = @{ tags = @('v*', '!v8.*') }; Tag = 'v8.1.0'; Runs = $false }
            @{ Push = @{ 'tags-ignore' = @('v*') }; Tag = 'v8.1.0'; Runs = $false }
            @{ Push = @{ branches = @('main') }; Tag = 'v8.1.0'; Runs = $false }
            @{ Push = @{ paths = @('src/**') }; Tag = 'v8.1.0'; Runs = $true }
            @{ Push = @{}; Tag = 'v8.1.0'; Runs = $true }
        ) {
            Test-PushRunsForTag -Push $Push -Tag $Tag | Should -Be $Runs
        }
    }

    Context 'the builder workflows' {
        It 'names as a builder every workflow that runs on a release tag or a release event, except the known non-builders' {
            $triggered = foreach ($file in Get-WorkflowFile) {
                $events = Get-WorkflowTrigger -Workflow (Read-Workflow $file.Name)
                if ($events.Contains('release') -or ($events.Contains('push') -and (Test-PushRunsForTag -Push $events['push'] -Tag 'v8.1.0'))) {
                    $file.Name
                }
            }
            $accounted = @(@($script:manifest.Builders.Workflow | Select-Object -Unique) + @($script:notBuilders.Keys))
            @($triggered | Sort-Object) | Should -Be @($accounted | Sort-Object)
        }

        It 'runs each builder on the event and the ref the manifest names for it' {
            foreach ($builder in $script:manifest.Builders) {
                $events = Get-WorkflowTrigger -Workflow (Read-Workflow $builder.Workflow)
                $ref = $builder.RefFormat -f '8.1.0'
                $because = "$($builder.Workflow) must run on the $($builder.Event) of $ref"
                $events.Contains($builder.Event) | Should -BeTrue -Because $because
                switch ($builder.Event) {
                    'push' { Test-PushRunsForTag -Push $events['push'] -Tag $ref | Should -BeTrue -Because $because }
                    'release' {
                        # Publishing a pre-release raises both of these activity types.
                        if ($events['release'].ContainsKey('types')) {
                            @($events['release']['types'] | Where-Object { $_ -in 'prereleased', 'published' }) | Should -Not -BeNullOrEmpty -Because $because
                        }
                    }
                    default { throw "No trigger check is known for the event $($builder.Event)." }
                }
            }
        }
    }

    Context 'the pre-releases' {
        # The release-event builders run for the pre-releases the push builders create, so each
        # creating step runs here, with the version outputs Get-VersionNumber writes for v8.1.0.
        It 'creates, from the push builders, exactly the pre-releases the release-event builders run for' {
            # Pester mocks only a command that exists, and the MinVer tool need not be installed.
            $definedMinver = $null -eq (Get-Command minver -ErrorAction SilentlyContinue)
            if ($definedMinver) { function global:minver { } }
            Mock -ModuleName package-helpers dotnet { }
            Mock -ModuleName package-helpers minver { '8.1.0' }
            Mock Invoke-RestMethod { $script:createdRelease = $Body | ConvertFrom-Json }
            $savedOutput = $env:GITHUB_OUTPUT
            $created = [Collections.Generic.List[string]]::new()
            try {
                foreach ($workflow in @($script:manifest.Builders | Where-Object Event -eq 'push' | ForEach-Object Workflow | Select-Object -Unique)) {
                    $text = Get-YamlWithoutCommentLine (Read-Workflow $workflow)
                    foreach ($id in Get-WorkflowJobId -Workflow $text) {
                        $steps = @(Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $text -Id $id))
                        foreach ($step in $steps) {
                            $run = Get-WorkflowStepRun -Step $step
                            if ($run -notmatch '\btag_name\b') { continue }
                            foreach ($output in @([regex]::Matches($run, '\$\{\{ steps\.([\w-]+)\.outputs\.([\w-]+) \}\}') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)) {
                                $producing = @($steps | Where-Object { $_ -match "(?m)^        id: $([regex]::Escape($output))[ \t]*$" })
                                $producing | Should -HaveCount 1 -Because "job $id of $workflow must have one step $output"
                                $prefix = [regex]::Match((Get-WorkflowStepRun -Step $producing[0]), '(?m)^Get-VersionNumber -projectPrefix "([a-z]+)"$')
                                $prefix.Success | Should -BeTrue -Because "step $output of $workflow must write its outputs through Get-VersionNumber"
                                $env:GITHUB_OUTPUT = Join-Path $TestDrive "versions-$([guid]::NewGuid().ToString('N')).txt"
                                Get-VersionNumber -projectPrefix $prefix.Groups[1].Value | Out-Null
                                foreach ($line in Get-Content -LiteralPath $env:GITHUB_OUTPUT) {
                                    $key, $value = $line -split '=', 2
                                    $run = $run.Replace("`${{ steps.$output.outputs.$key }}", $value)
                                }
                            }
                            $run = $run.Replace('${{ github.sha }}', '0123456789abcdef0123456789abcdef01234567').Replace('${{ env.API_URL }}', 'https://api.invalid/repos/test/repo')
                            $run | Should -Not -Match '\$\{\{' -Because "every expression in the step of $workflow that creates a release must be substituted by the test"
                            $script:createdRelease = $null
                            & ([scriptblock]::Create($run)) | Out-Null
                            $script:createdRelease.prerelease | Should -BeTrue -Because "$workflow must create a pre-release"
                            $created.Add($script:createdRelease.tag_name)
                        }
                    }
                }
            }
            finally {
                $env:GITHUB_OUTPUT = $savedOutput
                if ($definedMinver) { Remove-Item -LiteralPath function:global:minver }
            }
            $expected = @($script:manifest.Builders | Where-Object Event -eq 'release' | ForEach-Object { $_.RefFormat -f '8.1.0' })
            $expected | Should -HaveCount 2
            @($created | Sort-Object) | Should -Be @($expected | Sort-Object)
        }
    }

    Context 'the Pkg workflow matrices' {
        It 'declares in <Workflow> exactly the legs the manifest lists for it' -ForEach $script:producers {
            $text = Read-Workflow $Workflow
            $legs = switch ($Shape) {
                'Generated' { @(Get-GeneratedMatrixLeg -Workflow $text) }
                default { @(Get-StaticMatrixLeg -Job (Get-WorkflowJobText -Workflow $text -Id $Jobs[0])) }
            }
            $legs | Should -Not -BeNullOrEmpty -Because "$Workflow must declare its Data Standard legs"
            $fromWorkflow = @($legs | ForEach-Object {
                    $name = $_.$NameKey
                    "$name|$($_.standard_version)|$($_.provenance_file)|$name-SBOM.zip"
                } | Sort-Object)
            $fromWorkflow | Should -Be (Get-ManifestLeg $Workflow)
        }

        It 'passes each leg of <Workflow> through to the reusable workflow, in every job that calls it' -ForEach $script:producers {
            $text = Get-YamlWithoutCommentLine (Read-Workflow $Workflow)
            foreach ($id in $Jobs) {
                $job = Get-WorkflowJobText -Workflow $text -Id $id
                $job | Should -Match "(?m)^    uses: \./\.github/workflows/$([regex]::Escape($Reusable))[ \t]*$" -Because "$id must call $Reusable"
                foreach ($key in $NameKey, 'provenance_file', 'standard_version') {
                    $job | Should -Match "(?m)^      ${key}:[ \t]*\`$\{\{ matrix\.${key} \}\}[ \t]*$" -Because "$id must pass matrix.$key as $key"
                }
            }
        }

        It 'gives every job of <Workflow> that calls the reusable workflow the same legs' -ForEach $script:producers {
            $text = Get-YamlWithoutCommentLine (Read-Workflow $Workflow)
            switch ($Shape) {
                'Anchored' {
                    $anchor = [regex]::Match((Get-WorkflowJobText -Workflow $text -Id $Jobs[0]), '(?m)^    strategy: &([\w-]+)[ \t]*$')
                    $anchor.Success | Should -BeTrue -Because "$($Jobs[0]) must define the legs under a YAML anchor"
                    foreach ($id in $Jobs | Select-Object -Skip 1) {
                        Get-WorkflowJobText -Workflow $text -Id $id |
                            Should -Match "(?m)^    strategy: \*$([regex]::Escape($anchor.Groups[1].Value))[ \t]*$" -Because "$id must reuse the legs $($Jobs[0]) defines"
                    }
                }
                'Generated' {
                    foreach ($id in $Jobs) {
                        $job = Get-WorkflowJobText -Workflow $text -Id $id
                        $job | Should -Match '(?m)^        include: \$\{\{ fromJSON\(needs\.configure-matrix\.outputs\.include\) \}\}[ \t]*$' -Because "$id must read the generated legs"
                        @(Get-WorkflowJobNeed -Job $job) | Should -Contain 'configure-matrix'
                    }
                }
                'Inline' {
                    $Jobs | Should -HaveCount 1
                }
            }
        }

        It 'names the SBOM and provenance assets in <Reusable> after the package and provenance_file inputs' -ForEach $script:reusableWorkflows {
            $names = foreach ($ast in Get-WorkflowPowerShellAst -Workflow (Read-Workflow $Reusable) -Job 'attach-sbom-and-provenance-to-release') {
                $ast.FindAll({
                        param($node)
                        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
                        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
                        $node.Left.VariablePath.UserPath -ceq 'uploadName'
                    }, $true) | ForEach-Object { ConvertFrom-ParsableScript $_.Right.Extent.Text }
            }
            $expected = @(
                '"${{ inputs.provenance_file }}"'
                "`"`${{ inputs.$NameKey }}-SBOM.zip`""
            )
            @($names | Sort-Object) | Should -Be @($expected | Sort-Object)
        }

        It 'publishes the packages of <Workflow> on the push of the release tag, from the one job that holds the feed token' -ForEach $script:producers {
            $publishing = @(Get-PublishingJob -Workflow (Get-YamlWithoutCommentLine (Read-Workflow $Workflow)))
            $publishing | Should -HaveCount 1 -Because "$Workflow must publish from one job"
            $value = [regex]::Match($publishing[0], '(?m)^      publish_package:[ \t]*(.+?)[ \t]*$').Groups[1].Value
            # True, or an expression whose first operand is true on a push.
            $value | Should -Match "^(true|\`$\{\{ github\.event_name != 'workflow_dispatch' \|\| .+ \}\})$" -Because "$Workflow must publish on the push of the release tag"
        }

        It 'holds the packages of <Workflow> behind exactly the variables its publishing job requires' -ForEach $script:producers {
            $publishing = @(Get-PublishingJob -Workflow (Get-YamlWithoutCommentLine (Read-Workflow $Workflow)))
            $publishing | Should -HaveCount 1
            $condition = [regex]::Match($publishing[0], '(?m)^    if:[ \t]*(.+)$').Groups[1].Value
            $required = @([regex]::Matches($condition, "\bvars\.([A-Z0-9_]+) == 'true'") | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
            foreach ($package in $script:manifest.Packages | Where-Object Producer -ceq $Workflow) {
                @($package.PublicationHold | Sort-Object) | Should -Be $required -Because "$($package.Name) is held by the variables $Workflow publishes it behind"
            }
        }

        It 'promotes the templates of <Workflow> with the attestation companion the manifest requires' -ForEach @($script:producers | Where-Object { $_.Reusable -ne 'build-sdk-package.yml' }) {
            $publishing = @(Get-PublishingJob -Workflow (Get-YamlWithoutCommentLine (Read-Workflow $Workflow)))
            $publishing | Should -HaveCount 1
            $engine = [regex]::Match($publishing[0], '(?m)^      database_engine:[ \t]*(\S+)[ \t]*$')
            $engine.Success | Should -BeTrue -Because "$Workflow must pass its database engine to $Reusable"
            $reusable = Get-YamlWithoutCommentLine (Read-Workflow $Reusable)
            $steps = @(Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $reusable -Id 'promote-azure-package') |
                    ForEach-Object { Get-WorkflowStepRun -Step $_ } | Where-Object { $_ -match 'Invoke-Promote' })
            $steps | Should -HaveCount 1

            # Every leg of a workflow runs the same step with the same engine.
            $packages = @($script:manifest.Packages | Where-Object Producer -ceq $Workflow)
            $companion = @($packages.AttestationCompanion | Select-Object -Unique)
            $companion | Should -HaveCount 1
            $name = $packages[0].Name
            $script = $steps[0].Replace('${{ inputs.package_name }}', $name).Replace('${{ env.ARTIFACTS_PACKAGES_URL }}', 'https://packages.invalid')
            $script | Should -Not -Match '\$\{\{'

            $published = Invoke-TemplatePromotion -Script $script -Engine $engine.Groups[1].Value -ProbeStatus 200
            $published.ExitCode | Should -Be 0
            $published.Promoted | Should -Be @("$name.Attestation", $name) -Because 'a published companion is promoted first'
            $absent = Invoke-TemplatePromotion -Script $script -Engine $engine.Groups[1].Value -ProbeStatus 404
            switch ($companion[0]) {
                'Required' {
                    $absent.ExitCode | Should -Not -Be 0 -Because "$name must not promote without its companion"
                    $absent.Promoted | Should -BeNullOrEmpty
                }
                'Optional' {
                    $absent.ExitCode | Should -Be 0 -Because "$name may promote without its companion"
                    $absent.Promoted | Should -Be @($name)
                }
                default { throw "A template's companion is Required or Optional, not $($companion[0])." }
            }
        }

        It 'has a producer workflow in the manifest for every tag-triggered workflow that calls a reusable build' {
            $callers = foreach ($file in Get-WorkflowFile) {
                $text = Read-Workflow $file.Name
                $events = Get-WorkflowTrigger -Workflow $text
                if ((Get-YamlWithoutCommentLine $text) -match '(?m)^    uses: \./\.github/workflows/build-(sdk-package|minimal-template|populated-template)\.yml[ \t]*$' -and
                    $events.Contains('push') -and (Test-PushRunsForTag -Push $events['push'] -Tag 'v8.1.0')) {
                    $file.Name
                }
            }
            $fromManifest = @($script:manifest.Packages | Where-Object Kind -in 'Sdk', 'Template' | ForEach-Object Producer | Select-Object -Unique)
            @($callers | Sort-Object) | Should -Be @($fromManifest | Sort-Object)
        }
    }

    Context 'on-release.yml promotion' {
        It 'promotes, across every job, exactly the packages the manifest says on-prerelease.yml produces' {
            $text = Read-Workflow 'on-release.yml'
            $promoted = foreach ($job in Get-WorkflowJobId -Workflow $text) {
                foreach ($ast in Get-WorkflowPowerShellAst -Workflow $text -Job $job) {
                    Get-PromotedPackageName -Ast $ast
                }
            }
            $expected = @($script:manifest.Packages | Where-Object Producer -ceq 'on-prerelease.yml' | ForEach-Object Name)
            $expected | Should -HaveCount 9
            @($promoted | Sort-Object) | Should -Be @($expected | Sort-Object)
        }

        It 'promotes packages and images only through the helpers this group reads' {
            $text = Get-YamlWithoutCommentLine (Read-Workflow 'on-release.yml')
            foreach ($job in Get-WorkflowJobId -Workflow $text) {
                # The whole step is read, so a one-line run: or an action is seen as well as a script.
                foreach ($step in Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $text -Id $job)) {
                    $step | Should -Not -Match 'docker/build-push-action|packagesBatch|imagetools|docker\s+(tag|push)|\bcrane\b|\bskopeo\b|\boras\b' -Because "job $job must promote through Invoke-Promote, Invoke-ContractPromotion or Invoke-ReleaseImagePromotion.ps1"
                }
            }
        }

        # Each image promotion retags the image its PRE_IMAGE names, which a bash step composes;
        # that step runs here for v8.1.0.
        It 'retags, across every job, exactly the pre-release images the manifest names' {
            $text = Get-YamlWithoutCommentLine (Read-Workflow 'on-release.yml')
            $sources = [Collections.Generic.List[string]]::new()
            foreach ($job in Get-WorkflowJobId -Workflow $text) {
                $steps = @(Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $text -Id $job))
                foreach ($promotion in @($steps | Where-Object { (Get-WorkflowStepRun -Step $_) -match 'Invoke-ReleaseImagePromotion' })) {
                    Get-WorkflowStepRun -Step $promotion | Should -Match '(?m)^\./eng/ci/Invoke-ReleaseImagePromotion\.ps1 -Source \$env:PRE_IMAGE ' -Because "job $job must retag the image PRE_IMAGE names"
                    $output = [regex]::Match($promotion, '(?m)^          PRE_IMAGE: \$\{\{ steps\.([\w-]+)\.outputs\.PRE_IMAGE \}\}[ \t]*$')
                    $output.Success | Should -BeTrue -Because "job $job must read PRE_IMAGE from a step output"
                    $preparing = @($steps | Where-Object { $_ -match "(?m)^        id: $([regex]::Escape($output.Groups[1].Value))[ \t]*$" })
                    $preparing | Should -HaveCount 1
                    $preparing[0] | Should -Not -Match '(?m)^        shell:' -Because 'the step runs in the default bash shell, as it does here'
                    $run = (Get-WorkflowStepRun -Step $preparing[0]).Replace('${{ vars.IMAGE_NAME }}', 'example/dms-image')
                    $run | Should -Not -Match '\$\{\{'
                    $outputPath = Join-Path $TestDrive "image-$job.txt"
                    Set-Content -LiteralPath $outputPath -Value $null
                    $printed = $run | & env -i "PATH=$env:PATH" 'RELEASE_REF=v8.1.0' "GITHUB_OUTPUT=$outputPath" bash -e 2>&1
                    $LASTEXITCODE | Should -Be 0 -Because ($printed | Out-String)
                    $image = @(Get-Content -LiteralPath $outputPath | Where-Object { $_ -like 'PRE_IMAGE=*' })
                    $image | Should -HaveCount 1
                    $sources.Add($image[0].Substring('PRE_IMAGE='.Length))
                }
            }
            $expected = @((Get-ReleaseManifest -DmsImageRepository 'example/dms-image').Images | ForEach-Object { "$($_.Repository):$($_.PrereleasePrefix)8.1.0" })
            $expected | Should -HaveCount 2
            @($sources | Sort-Object) | Should -Be @($expected | Sort-Object)
        }

        # The promotion steps run for real in a child process, against a release source whose
        # contracts each declare a different version, with Invoke-Promote and
        # Invoke-ContractPromotion replaced by an alias, and Invoke-Promote recording the request
        # it would send. Each package must be promoted at the version the manifest derives for it.
        # The release is a pre-release version whose label carries a v, because that is where the
        # version functions differ in how they carry it.
        It 'promotes each package at the version the manifest derives from the release source' {
            $releaseVersion = '8.2.0-preview.1'
            $source = Join-Path $TestDrive 'promotion-source'
            New-ReleaseSource -Root $source
            # The promotion steps import package-helpers.psm1 from the working directory, and its
            # version functions read their files beside it, so the copy reads this release source.
            Copy-Item -LiteralPath (Join-Path $script:repoRoot 'package-helpers.psm1') -Destination $source
            New-Item -ItemType Directory -Force -Path (Join-Path $source 'eng/verification') | Out-Null
            Copy-Item -LiteralPath (Join-Path $script:repoRoot 'eng/verification/ContractPackageComparison.psm1') -Destination (Join-Path $source 'eng/verification')

            $text = Get-YamlWithoutCommentLine (Read-Workflow 'on-release.yml')
            $scripts = @(
                foreach ($step in Get-WorkflowJobStep -Job (Get-WorkflowJobText -Workflow $text -Id 'promote-azure-artifact')) {
                    $run = Get-WorkflowStepRun -Step $step
                    if ($run -notmatch 'Invoke-Promote|Invoke-ContractPromotion') { continue }
                    # Get-VersionNumber, which the workflow runs for steps.tool-release-source, reads
                    # the release version from the tag; the release version stands in for it.
                    $run = $run.Replace('${{ env.ARTIFACTS_PACKAGES_URL }}', 'https://packages.invalid').
                        Replace('${{ env.ARTIFACTS_FEED_URL }}', 'https://feed.invalid/index.json').
                        Replace('${{ steps.tool-release-source.outputs.dms-v }}', $releaseVersion)
                    $run | Should -Not -Match '\$\{\{' -Because 'every expression in a promotion step must be substituted by the test'
                    $run
                }
            )
            $scripts.Count | Should -Be 9

            $capture = Join-Path $TestDrive 'promoted.txt'
            $driver = Join-Path $TestDrive 'promote-driver.ps1'
            $stepFiles = for ($i = 0; $i -lt $scripts.Count; $i++) {
                $path = Join-Path $TestDrive "promote-step-$i.ps1"
                Set-Content -LiteralPath $path -Value $scripts[$i]
                $path
            }
            Set-Content -LiteralPath $driver -Value @"
`$ErrorActionPreference = 'Stop'
`$env:RELEASE_REF = 'v$releaseVersion'
`$env:ARTIFACTS_USERNAME = 'user'
`$env:ARTIFACTS_API_KEY = 'key'
function Save-ContractPromotion { param(`$PackagesURL, `$Username, `$Password, `$ServiceIndexUrl, `$ApiKey, `$PackageName, `$Version) Add-Content -LiteralPath '$capture' -Value "`$PackageName|`$Version" }
# Invoke-Promote runs as it is; the promotion request it sends is recorded instead.
function Save-WebRequest { param(`$Method, `$ContentType, `$Credential, `$URI, `$Body, [switch] `$UseBasicParsing) if (`$URI -like '*/nuget/packagesBatch*') { `$package = (`$Body | ConvertFrom-Json).packages[0]; Add-Content -LiteralPath '$capture' -Value "`$(`$package.id)|`$(`$package.version)" } }
Set-Alias -Name Invoke-ContractPromotion -Value Save-ContractPromotion -Scope Global
Set-Alias -Name Invoke-WebRequest -Value Save-WebRequest -Scope Global
Set-Location -LiteralPath '$source'
$(($stepFiles | ForEach-Object { "& { . '$_' }" }) -join "`n")
"@
            $output = & pwsh -NoProfile -File $driver 2>&1 | Out-String
            $LASTEXITCODE | Should -Be 0 -Because $output

            $promoted = @{}
            foreach ($line in Get-Content -LiteralPath $capture) {
                $name, $version = $line -split '\|', 2
                $promoted[$name] = $version
            }
            $packages = @($script:manifest.Packages | Where-Object Producer -ceq 'on-prerelease.yml')
            @($promoted.Keys | Sort-Object) | Should -Be @($packages.Name | Sort-Object)
            foreach ($package in $packages) {
                $promoted[$package.Name] | Should -BeExactly (Get-ReleasePackageVersion -Package $package -ReleaseVersion $releaseVersion -SourceRoot $source) -Because "on-release.yml must promote $($package.Name) at its manifest version"
            }
        }
    }

    Context 'on-prerelease.yml publishing' {
        It 'publishes, from every job that holds the feed token, exactly the packages the manifest says it produces' {
            $text = Get-YamlWithoutCommentLine (Read-Workflow 'on-prerelease.yml')
            $names = Get-WorkflowEnvValue -Workflow $text
            $published = foreach ($job in Get-WorkflowJobId -Workflow $text) {
                $jobText = Get-WorkflowJobText -Workflow $text -Id $job
                if ($jobText -notmatch 'secrets\.AZURE_ARTIFACTS_') { continue }
                $variables = @([regex]::Matches($jobText, '\$\{\{ env\.(\w+_PACKAGE_NAME) \}\}') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
                $variables | Should -HaveCount 1 -Because "job $job holds the feed token, so it must name through env the one package it publishes"
                $names.ContainsKey($variables[0]) | Should -BeTrue -Because "env.$($variables[0]) must be set at the top of on-prerelease.yml"
                $names[$variables[0]]
            }
            $expected = @($script:manifest.Packages | Where-Object Producer -ceq 'on-prerelease.yml' | ForEach-Object Name)
            $expected | Should -HaveCount 9
            @($published | Sort-Object) | Should -Be @($expected | Sort-Object)
        }
    }

    Context 'attached assets' {
        It 'attaches, across every uploading job of on-prerelease.yml, exactly the assets of the packages it produces' {
            $text = Read-Workflow 'on-prerelease.yml'
            $attached = foreach ($job in Get-UploadingJob -Workflow $text) {
                $names = @(Get-AttachedAssetName -Workflow $text -Job $job)
                $names | Should -Not -BeNullOrEmpty -Because "job $job uploads a release asset in a form this guard cannot read"
                $names
            }
            $expected = @(
                $script:manifest.Packages | Where-Object Producer -ceq 'on-prerelease.yml' |
                    ForEach-Object { $_.Sbom; $_.Provenance } | Where-Object { $_ }
                $script:manifest.ExtraAssets
            )
            $expected | Should -HaveCount 11
            @($attached | Sort-Object) | Should -Be @($expected | Sort-Object)
        }

        It 'attaches release assets only where this group reads them' {
            $uploaders = foreach ($file in Get-WorkflowFile) {
                foreach ($job in Get-UploadingJob -Workflow (Read-Workflow $file.Name)) { "$($file.Name)|$job" }
            }
            # on-prerelease.yml is read job by job above; each reusable build attaches in one job,
            # whose asset names the Pkg workflow matrices pin.
            $read = @(
                $uploaders | Where-Object { $_ -like 'on-prerelease.yml|*' }
                'build-sdk-package.yml', 'build-minimal-template.yml', 'build-populated-template.yml' |
                    ForEach-Object { "$_|attach-sbom-and-provenance-to-release" }
            )
            @($uploaders | Sort-Object) | Should -Be @($read | Sort-Object)
        }
    }
}
