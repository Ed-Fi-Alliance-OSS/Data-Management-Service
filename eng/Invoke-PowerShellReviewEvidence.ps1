# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

<#
.SYNOPSIS
Collects the parser, AST, and PSScriptAnalyzer evidence of a PowerShell configuration-flow review.

.DESCRIPTION
Runs the mechanical checks of .agents/reviews/powershell-configuration-flow.md section 2 on the
given Git-tracked PowerShell files: the stock parser with its errors captured, AST queries for
one trace, and the pinned PSScriptAnalyzer with the loaded version asserted. Output
carries IDs, locations, and symbolic source text only, under the guide's output rules; parser and
analyzer messages are never printed. Reviewed files are parsed and analyzed, never run.

Use it only when this script and eng/RequiredResources.psd1 match the base of the reviewed diff
(see the guide). The status block comes first:

    EVIDENCE COMPLETE                 exit 0: all three checks ran
    EVIDENCE INCOMPLETE: <checks>     exit 3: the AST check was skipped or the analyzer failed
    EVIDENCE NOT COLLECTED: <reason>  exit 2: the input was rejected and no check ran

Parser errors and analyzer findings are evidence, not failures.

.PARAMETER Variable
Variable, without '$', whose writes and splats the AST queries trace.

.PARAMETER Command
Command pattern, wildcards allowed, whose call sites the AST queries trace.

.PARAMETER CalleeFile
Repository-relative script that receives the splat. Only its top-level param() declarations let a
parameter name print by name in call and splat output, and the param lines list script-level
parameters and defaults only. Function parameters, in this file or an affected file, are neither
listed nor matched: to verify a call to a function, inspect that function's declaration (its
signature parameters or its body param()) with the stock AST, as the guide describes.

.PARAMETER Path
Repository-relative affected PowerShell files, given after the named options.

.EXAMPLE
pwsh -NoProfile -File eng/Invoke-PowerShellReviewEvidence.ps1 -Variable callerVariable -Command '*callee-name*' -CalleeFile path/to/callee.ps1 path/to/changed.ps1 path/to/caller.psm1
#>

# Positional binding is off so that every positional argument lands in $Path, never in a trace option.
[CmdletBinding(PositionalBinding = $false)]
param(
    [string] $Variable,

    [string] $Command,

    [string] $CalleeFile,

    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $Path
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot)).TrimEnd('\', '/')
$L = 'System.Management.Automation.Language'
$powerShellExtensions = @('.ps1', '.psm1', '.psd1')
# Run separately, as eng/Invoke-StagedPowerShellAnalysis.ps1 does.
$analyzerSplitRules = @('PSProvideCommentHelp', 'PSReservedCmdletChar')

# A file argument is accepted only when it names an existing file inside the repository and no
# folder on the way is a link. Anything else, including a stray token or a misspelled option that
# the remaining-arguments list collected, rejects the whole call.
function Resolve-RepositoryFile {
    [OutputType([pscustomobject])]
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string] $Value
    )

    $result = [pscustomobject]@{ Problem = $null; Relative = $null; Full = $null }
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value.StartsWith('-')) {
        $result.Problem = "unexpected argument '$Value'"
        return $result
    }

    $candidate = if ([System.IO.Path]::IsPathRooted($Value)) { $Value } else { Join-Path $repositoryRoot $Value }
    $full = [System.IO.Path]::GetFullPath($candidate)
    $prefix = $repositoryRoot + [System.IO.Path]::DirectorySeparatorChar
    # Exact case: on a case-sensitive file system a differently cased folder is a different folder,
    # so an absolute path whose root differs only in case is rejected rather than guessed.
    $insideRepository = $full.StartsWith($prefix, [System.StringComparison]::Ordinal)
    # A Windows drive letter is case-insensitive even where a folder is case-sensitive, so only the
    # drive letter may differ in case; every folder after it still matches exactly.
    if (-not $insideRepository -and $IsWindows -and $prefix.Length -gt 2 -and $prefix[1] -eq ':' -and $full.Length -gt 2) {
        $insideRepository = [string]::Equals($full.Substring(0, 2), $prefix.Substring(0, 2), [System.StringComparison]::OrdinalIgnoreCase) -and
            $full.Substring(2).StartsWith($prefix.Substring(2), [System.StringComparison]::Ordinal)
    }
    if (-not $insideRepository) {
        $result.Problem = "'$Value' is outside the repository"
        return $result
    }

    $current = $repositoryRoot
    foreach ($segment in $full.Substring($prefix.Length).Split([char[]]@('\', '/'))) {
        $current = Join-Path $current $segment
        if (-not ([System.IO.File]::Exists($current) -or [System.IO.Directory]::Exists($current))) {
            $result.Problem = "'$Value' is not an existing file in the repository"
            return $result
        }
        if ([System.IO.File]::GetAttributes($current) -band [System.IO.FileAttributes]::ReparsePoint) {
            $result.Problem = "'$Value' passes through a link"
            return $result
        }
    }
    if (-not [System.IO.File]::Exists($full)) {
        $result.Problem = "'$Value' is not an existing file in the repository"
        return $result
    }

    $result.Relative = $full.Substring($prefix.Length).Replace('\', '/')
    $result.Full = $full
    return $result
}

# Why a resolved file is left out: not PowerShell, generated build output, or not tracked by Git
# (ignored and generated output such as .derived/, artifacts/, and test results is untracked).
function Get-ExclusionReason {
    [OutputType([string])]
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [pscustomobject] $File,

        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]] $Tracked
    )

    if ([System.IO.Path]::GetExtension($File.Relative) -notin $powerShellExtensions) { return 'not PowerShell' }
    $segments = $File.Relative -split '/'
    if ($segments -contains 'bin' -or $segments -contains 'obj') { return 'generated (bin/obj)' }
    # Exact case: Git paths are case-sensitive, so only the tracked spelling counts.
    if ($File.Relative -cnotin $Tracked) { return 'not tracked' }
    return $null
}

$arguments = @(if ($null -ne $Path) { $Path })
$rejections = [System.Collections.Generic.List[string]]::new()
$resolved = [System.Collections.Generic.List[object]]::new()
if ($arguments.Count -eq 0) { $rejections.Add('no file given') }
foreach ($argument in $arguments) {
    $file = Resolve-RepositoryFile -Value $argument
    if ($file.Problem) { $rejections.Add($file.Problem) } else { $resolved.Add($file) }
}
$callee = $null
if ($PSBoundParameters.ContainsKey('CalleeFile')) {
    $callee = Resolve-RepositoryFile -Value $CalleeFile
    if ($callee.Problem) { $rejections.Add("-CalleeFile: $($callee.Problem)") }
}

$kept = [System.Collections.Generic.List[object]]::new()
$excluded = [System.Collections.Generic.List[string]]::new()
if ($rejections.Count -eq 0) {
    $relativePaths = @($resolved | ForEach-Object { $_.Relative }) + @(if ($callee) { $callee.Relative })
    $listing = (& git -C $repositoryRoot ls-files -z -- @relativePaths) -join ''
    if ($LASTEXITCODE -ne 0) {
        $rejections.Add('git ls-files failed')
    }
    else {
        $tracked = @($listing.Split([char]0, [System.StringSplitOptions]::RemoveEmptyEntries))
        foreach ($file in $resolved) {
            $reason = Get-ExclusionReason -File $file -Tracked $tracked
            if ($reason) { $excluded.Add(('excluded: {0} ({1})' -f $file.Relative, $reason)) }
            elseif ($file.Relative -cnotin @($kept | ForEach-Object { $_.Relative })) { $kept.Add($file) }
        }
        if ($callee) {
            $calleeReason = Get-ExclusionReason -File $callee -Tracked $tracked
            if ($calleeReason) { $rejections.Add(('-CalleeFile: {0} ({1})' -f $callee.Relative, $calleeReason)) }
        }
        if ($kept.Count -eq 0 -and $rejections.Count -eq 0) { $rejections.Add('no eligible file') }
    }
}

if ($rejections.Count -gt 0) {
    'EVIDENCE NOT COLLECTED: {0}' -f ($rejections -join '; ')
    $excluded
    exit 2
}

# Parser: the stock parser with its error list captured; IDs and locations only.
$parserLines = [System.Collections.Generic.List[string]]::new()
$asts = [System.Collections.Specialized.OrderedDictionary]::new([System.StringComparer]::Ordinal)
$parseErrorCount = 0
foreach ($file in $kept) {
    $tokens = $null
    $errors = $null
    $asts[$file.Relative] = [System.Management.Automation.Language.Parser]::ParseFile($file.Full, [ref]$tokens, [ref]$errors)
    foreach ($parseError in @($errors)) {
        $parserLines.Add(('{0}:{1}:{2}: {3}' -f $file.Relative, $parseError.Extent.StartLineNumber, $parseError.Extent.StartColumnNumber, $parseError.ErrorId))
        $parseErrorCount++
    }
}
$parsedFileCount = $kept.Count
$calleeParameters = @()
if ($callee) {
    # A callee that is also an affected file is parsed and counted once, above. A callee given only
    # through -CalleeFile is parsed here and counted in the parser summary, but not analyzed.
    if ($asts.Contains($callee.Relative)) {
        $calleeAst = $asts[$callee.Relative]
    }
    else {
        $calleeTokens = $null
        $calleeErrors = $null
        $calleeAst = [System.Management.Automation.Language.Parser]::ParseFile($callee.Full, [ref]$calleeTokens, [ref]$calleeErrors)
        $parsedFileCount++
        foreach ($parseError in @($calleeErrors)) {
            $parserLines.Add(('{0}:{1}:{2}: {3} (callee)' -f $callee.Relative, $parseError.Extent.StartLineNumber, $parseError.Extent.StartColumnNumber, $parseError.ErrorId))
            $parseErrorCount++
        }
    }
    if ($calleeAst.ParamBlock) {
        $calleeParameters = @($calleeAst.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
    }
}
$parserStatus = 'ran ({0} files, {1} errors)' -f $parsedFileCount, $parseErrorCount

# AST: the queries and renderer under the guide's output rules. A value prints only when it is a
# variable reference or an ENV:NAME sentinel; a key, member, or call-site parameter prints by name
# only when the callee declares it; everything else, command targets included, prints as its node
# type and location.
$show = {
    param($e)
    if ($null -eq $e) { return '(none)' }
    $symbolic = $e -is "$L.VariableExpressionAst" -or
        ($e -is "$L.StringConstantExpressionAst" -and $e.Value -match '^ENV:[A-Za-z_]\w*$')
    if ($symbolic) { $e.Extent.Text } else { '<literal withheld>' }
}
$at = {
    param($e)
    if ($null -eq $e) { '(none)' } else { '<{0} @{1}:{2}>' -f $e.GetType().Name, $e.Extent.StartLineNumber, $e.Extent.StartColumnNumber }
}
$key = {
    param($e)
    if ($e -is "$L.StringConstantExpressionAst" -and $e.Value -in $calleeParameters) { $e.Value }
    elseif ($e -is "$L.VariableExpressionAst") { $e.Extent.Text }
    else { & $at $e }
}
$written = {
    param($e)
    if ($e -is "$L.ConvertExpressionAst") { & $written $e.Child }
    elseif ($e -is "$L.VariableExpressionAst") { $e.Extent.Text }
    elseif ($e -is "$L.MemberExpressionAst") { '{0}.{1}' -f (& $written $e.Expression), (& $key $e.Member) }
    elseif ($e -is "$L.IndexExpressionAst") { '{0}[{1}]' -f (& $written $e.Target), (& $key $e.Index) }
    else { & $at $e }
}
$rootName = {
    param($e)
    while ($e -and $e -isnot "$L.VariableExpressionAst") {
        $e = if ($e -is "$L.MemberExpressionAst") { $e.Expression }
        elseif ($e -is "$L.IndexExpressionAst") { $e.Target }
        elseif ($e -is "$L.ConvertExpressionAst") { $e.Child }
        else { $null }
    }
    if ($e) { $e.VariablePath.UserPath }
}
$assignedValue = {
    param($s)
    if ($s -is "$L.PipelineAst" -and $s.PipelineElements.Count -eq 1) { $s = $s.PipelineElements[0] }
    if ($s -is "$L.CommandExpressionAst") { $s.Expression } else { $s }
}

$astLines = [System.Collections.Generic.List[string]]::new()
$traced = -not [string]::IsNullOrEmpty($Variable) -or -not [string]::IsNullOrEmpty($Command)
if ($traced) {
    foreach ($entry in $asts.GetEnumerator()) {
        $relative = $entry.Key
        $ast = $entry.Value

        # Call sites: the command by pattern, every invocation that splats the variable, and every
        # invocation with a computed target. Trace a computed target as a value.
        $calls = $ast.FindAll({
                param($n)
                if ($n -isnot "$L.CommandAst") { return $false }
                $name = $n.GetCommandName()
                ($Command -and $null -ne $name -and $name -like $Command) -or
                ($null -eq $name -and $n.InvocationOperator -ne 'Unknown') -or
                ($Variable -and @($n.CommandElements | Where-Object { $_ -is "$L.VariableExpressionAst" -and $_.Splatted -and $_.VariablePath.UserPath -eq $Variable }).Count -gt 0)
            }, $true)
        foreach ($call in $calls) {
            $name = $call.GetCommandName()
            $match = if ($Command -and $null -ne $name -and $name -like $Command) { ' matches -Command' } elseif ($null -eq $name) { ' computed' } else { '' }
            $uses = @($call.CommandElements[0].FindAll({ param($v) $v -is "$L.VariableExpressionAst" }, $true) | ForEach-Object { '$' + $_.VariablePath.UserPath }) -join ','
            $named = @($call.CommandElements | Where-Object { $_ -is "$L.CommandParameterAst" } |
                    ForEach-Object { if ($_.ParameterName -in $calleeParameters) { $_.ParameterName } else { & $at $_ } }) -join ','
            $splats = @($call.CommandElements | Where-Object { $_ -is "$L.VariableExpressionAst" -and $_.Splatted } | ForEach-Object { $_.VariablePath.UserPath }) -join ','
            $astLines.Add(('call {0}:{1}: target {2}{3} uses [{4}]; named [{5}]; splats [{6}]' -f $relative, $call.Extent.StartLineNumber, (& $at $call.CommandElements[0]), $match, $uses, $named, $splats))
        }

        # Declared parameters and their defaults.
        if ($ast.ParamBlock) {
            foreach ($parameter in $ast.ParamBlock.Parameters) {
                $astLines.Add(('param {0}:{1}: {2} = {3}' -f $relative, $parameter.Extent.StartLineNumber, $parameter.Name.Extent.Text, (& $show $parameter.DefaultValue)))
            }
        }

        # Every write to the variable: whole assignments (with each hashtable branch's key set),
        # member and index writes, and Add or Remove calls.
        if ($Variable) {
            $writes = $ast.FindAll({
                    param($n)
                    ($n -is "$L.AssignmentStatementAst" -and (& $rootName $n.Left) -eq $Variable) -or
                    ($n -is "$L.InvokeMemberExpressionAst" -and $n.Member.Value -in 'Add', 'Remove' -and (& $rootName $n.Expression) -eq $Variable)
                }, $true)
            foreach ($write in $writes) {
                $isCall = $write -is "$L.InvokeMemberExpressionAst"
                $isWhole = -not $isCall -and $write.Left -is "$L.VariableExpressionAst"
                $memberArguments = @(if ($isCall -and $write.Arguments) { $write.Arguments })
                $target = if ($isCall) { '{0}.{1}({2})' -f (& $written $write.Expression), $write.Member.Value, (& $key $(if ($memberArguments.Count) { $memberArguments[0] })) }
                elseif ($isWhole) { 'whole variable' }
                else { & $written $write.Left }
                $keys = if ($isWhole) {
                    @($write.Right.FindAll({ param($h) $h -is "$L.HashtableAst" }, $true) |
                            ForEach-Object { @($_.KeyValuePairs | ForEach-Object { & $key $_.Item1 }) -join ',' }) -join ' | '
                }
                else { '' }
                $shown = if ($isCall) { & $show $(if ($memberArguments.Count -gt 1) { $memberArguments[1] }) }
                elseif ($isWhole) { '(not rendered)' }
                else { & $show (& $assignedValue $write.Right) }
                $astLines.Add(('write {0}:{1}: {2}; keys [{3}]; value {4}' -f $relative, $write.Extent.StartLineNumber, $target, $keys, $shown))
            }
        }
    }
    $traceLabel = @(
        if ($Variable) { "-Variable $Variable" }
        if ($Command) { "-Command $Command" }
        if ($callee) { "-CalleeFile $($callee.Relative)" }
    ) -join ', '
    $astStatus = 'ran (trace: {0})' -f $traceLabel
}
else {
    $astStatus = 'skipped (no trace)'
}

# Analyzer: the pinned version from eng/RequiredResources.psd1, asserted after import, with the
# repository's rule split. Rule IDs and locations only.
$analyzerLines = [System.Collections.Generic.List[string]]::new()
$analyzerFailed = $true
$pinnedVersion = $null
try {
    $pinnedVersion = [string](Import-PowerShellDataFile -LiteralPath (Join-Path $repositoryRoot 'eng/RequiredResources.psd1')).PSScriptAnalyzer.version
}
catch {
    $pinnedVersion = $null
}
if (-not $pinnedVersion) {
    $analyzerStatus = 'failed (no pinned version in eng/RequiredResources.psd1)'
}
else {
    $imported = $true
    try {
        Import-Module PSScriptAnalyzer -RequiredVersion $pinnedVersion -ErrorAction Stop
    }
    catch {
        $imported = $false
        # A fixed label and the exception type only: a thrown message, even a single token, can
        # become the error ID and can quote source.
        $analyzerStatus = 'failed (import: {0})' -f $_.Exception.GetType().Name
    }
    if ($imported) {
        $loaded = @(Get-Module -Name PSScriptAnalyzer)
        $loadedVersions = @($loaded | ForEach-Object { [string]$_.Version })
        if ($loaded.Count -ne 1 -or [version]$loaded[0].Version -ne [version]$pinnedVersion) {
            $loadedText = if ($loadedVersions.Count) { $loadedVersions -join ',' } else { 'none' }
            $analyzerStatus = 'failed (version mismatch: loaded {0}, pinned {1})' -f $loadedText, $pinnedVersion
        }
        else {
            try {
                $records = foreach ($file in $kept) {
                    Invoke-ScriptAnalyzer -Path $file.Full -ExcludeRule $analyzerSplitRules -ErrorAction Stop
                    foreach ($rule in $analyzerSplitRules) {
                        Invoke-ScriptAnalyzer -Path $file.Full -IncludeRule $rule -ErrorAction Stop
                    }
                }
                $found = @($records | ForEach-Object {
                        $relativeScript = [System.IO.Path]::GetRelativePath($repositoryRoot, $_.ScriptPath).Replace('\', '/')
                        '{0}:{1}:{2} {3} {4}' -f $relativeScript, $_.Line, $_.Column, $_.Severity, $_.RuleName
                    } | Sort-Object -Unique)
                foreach ($line in $found) { $analyzerLines.Add($line) }
                $analyzerStatus = 'ran (PSScriptAnalyzer {0} asserted, {1} findings)' -f $pinnedVersion, $found.Count
                $analyzerFailed = $false
            }
            catch {
                $analyzerLines.Clear()
                $analyzerStatus = 'failed (execution: {0})' -f $_.Exception.GetType().Name
            }
        }
    }
}

$incomplete = @(
    if (-not $traced) { 'ast' }
    if ($analyzerFailed) { 'analyzer' }
)
if ($incomplete.Count) { 'EVIDENCE INCOMPLETE: {0}' -f ($incomplete -join ', ') } else { 'EVIDENCE COMPLETE' }
'parser: {0}' -f $parserStatus
'ast: {0}' -f $astStatus
'analyzer: {0}' -f $analyzerStatus
$excluded
'--- parser'
if ($parserLines.Count) { $parserLines } else { '(no parse errors)' }
'--- ast'
if (-not $traced) { '(skipped)' } elseif ($astLines.Count) { $astLines } else { '(no matches)' }
'--- analyzer'
if ($analyzerFailed) { '(not run)' } elseif ($analyzerLines.Count) { $analyzerLines } else { '(no findings)' }

exit $(if ($incomplete.Count) { 3 } else { 0 })
