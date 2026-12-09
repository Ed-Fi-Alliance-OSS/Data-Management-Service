# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

# Tests for eng/Invoke-PowerShellReviewEvidence.ps1. Each run uses a throwaway Git repository that
# holds a copy of the entry point and of eng/RequiredResources.psd1, so tracked, untracked, ignored,
# and generated files are real. The analyzer checks need the pinned PSScriptAnalyzer installed.

BeforeAll {
    $script:sourceRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
    $script:root = Join-Path ([System.IO.Path]::GetTempPath()) "review-evidence-$([guid]::NewGuid().ToString('N'))"
    $script:repo = Join-Path $script:root 'repo'
    $script:outside = Join-Path $script:root 'outside'
    $script:pwsh = (Get-Process -Id $PID).Path

    function script:Write-RepoFile([string] $RelativePath, [string] $Text) {
        $file = Join-Path $script:repo $RelativePath
        New-Item -ItemType Directory -Path (Split-Path $file) -Force | Out-Null
        Set-Content -LiteralPath $file -Value $Text
    }

    New-Item -ItemType Directory -Path $script:repo, $script:outside -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $script:sourceRoot 'eng/Invoke-PowerShellReviewEvidence.ps1') -Destination (New-Item -ItemType Directory -Path (Join-Path $script:repo 'eng') -Force)
    Copy-Item -LiteralPath (Join-Path $script:sourceRoot 'eng/RequiredResources.psd1') -Destination (Join-Path $script:repo 'eng')
    $script:entry = Join-Path $script:repo 'eng/Invoke-PowerShellReviewEvidence.ps1'
    # The pin comes from the copied fixture, so a pin change needs no test change; the mismatch
    # version is derived from it and always differs.
    $script:pinnedVersion = [string](Import-PowerShellDataFile -LiteralPath (Join-Path $script:repo 'eng/RequiredResources.psd1')).PSScriptAnalyzer.version
    $pinned = [version]$script:pinnedVersion
    $script:mismatchedVersion = [string][version]::new($pinned.Major + 1, 0, 0)

    Write-RepoFile 'caller.ps1' @'
param(
    [string] $Root = 'C:\literal-root',
    [int] $Count = 42,
    [string] $Name = 'ENV:DB_NAME',
    [string] $Plain
)
$params = @{ DbName = 'ENV:DB_NAME'; Secret = 'literal-secret'; Extra = 'literal-extra' }
$params.Other = 'literal-other'
$params['Third'] = $Plain
$params.Add('Fourth', 'literal-add')
& ./callee.ps1 @params
& $Root -X 'literal-arg'
& ./callee.ps1 -DbName $Plain -Password 'literal-pass'
'@
    Write-RepoFile 'callee.ps1' 'param([string] $DbName, [string] $Secret, [string] $Other)'
    Write-RepoFile 'broken.ps1' @'
function Get-Broken {
    $x = 'literal-broken'
    if ($x) {
'@
    Write-RepoFile 'aliased.ps1' "gci -Path 'literal-alias' | Out-Null"
    Write-RepoFile 'sentinel.ps1' "Set-Content -LiteralPath (Join-Path `$PSScriptRoot 'executed.txt') -Value 'ran'"
    Write-RepoFile 'sentinel.psm1' "Set-Content -LiteralPath (Join-Path `$PSScriptRoot 'executed-module.txt') -Value 'ran'"
    Write-RepoFile 'dir with space/b.ps1' 'param([string] $Value)'
    Write-RepoFile 'bin/generated.ps1' 'function Get-Generated {'
    Write-RepoFile 'notes.txt' 'not PowerShell'
    Write-RepoFile '.gitignore' '.derived/'
    git -C $script:repo init --quiet
    git -C $script:repo add --all
    git -C $script:repo add --force bin/generated.ps1
    git -C $script:repo -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false commit --quiet -m fixture
    # Created after the commit: an ignored file, an untracked file, a file outside, and a link out.
    Write-RepoFile '.derived/ignored.ps1' 'function Get-Ignored {'
    Write-RepoFile 'untracked.ps1' 'function Get-Untracked {'
    Set-Content -LiteralPath (Join-Path $script:outside 'x.ps1') -Value 'param()'
    $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    New-Item -ItemType $linkType -Path (Join-Path $script:repo 'linked') -Target $script:outside | Out-Null

    # The exact command form agents use, as a child process started outside the repository. On Linux
    # and macOS, PowerShell expands wildcards in unquoted native arguments, splatted values included,
    # against the working directory, so a pattern that matches a file there arrives as file names.
    function script:Invoke-Evidence([string[]] $Arguments) {
        Push-Location $script:root
        try {
            $output = @(& $script:pwsh -NoProfile -File $script:entry @Arguments 2>&1 | ForEach-Object { "$_" })
            [pscustomobject]@{ ExitCode = $LASTEXITCODE; Lines = $output; Text = $output -join "`n" }
        }
        finally { Pop-Location }
    }

    # In-process run, so Pester mocks reach the commands the entry point calls. Named options go in a
    # hashtable: splatting a string array would pass '-Variable' as a plain positional value.
    function script:Invoke-EvidenceInProcess([hashtable] $Named, [string[]] $Files) {
        $global:LASTEXITCODE = 0
        $output = @(& $script:entry @Named @Files | ForEach-Object { "$_" })
        [pscustomobject]@{ ExitCode = $global:LASTEXITCODE; Lines = $output; Text = $output -join "`n" }
    }
}

AfterAll {
    $link = Join-Path $script:repo 'linked'
    if (Test-Path -LiteralPath $link) { [System.IO.Directory]::Delete($link, $false) }
    Remove-Item -LiteralPath $script:root -Recurse -Force -ErrorAction SilentlyContinue
}

Describe 'Invoke-PowerShellReviewEvidence parser evidence' {
    It 'captures parse errors as path, location and error ID, without message text' {
        $result = Invoke-Evidence @('-Variable', 'x', 'broken.ps1')

        $result.ExitCode | Should -Be 0
        $result.Lines[0] | Should -Be 'EVIDENCE COMPLETE'
        $result.Lines | Should -Contain 'parser: ran (1 files, 2 errors)'
        $result.Lines | Should -Contain 'broken.ps1:3:13: MissingEndCurlyBrace'
        $result.Lines | Should -Contain 'broken.ps1:1:21: MissingEndCurlyBrace'
        $result.Text | Should -Not -Match 'literal-broken'
    }

    It 'counts a callee once in the parser summary, given <Name>' -ForEach @(
        @{ Name = 'only through -CalleeFile'; Arguments = @('-Variable', 'x', '-CalleeFile', 'broken.ps1', 'caller.ps1'); Suffix = ' (callee)' }
        @{ Name = 'also as an affected file'; Arguments = @('-Variable', 'x', '-CalleeFile', 'broken.ps1', 'caller.ps1', 'broken.ps1'); Suffix = '' }
    ) {
        $result = Invoke-Evidence $Arguments

        $result.ExitCode | Should -Be 0
        $result.Lines | Should -Contain 'parser: ran (2 files, 2 errors)'
        $result.Lines | Should -Contain "broken.ps1:3:13: MissingEndCurlyBrace$Suffix"
        $result.Lines | Should -Contain "broken.ps1:1:21: MissingEndCurlyBrace$Suffix"
        @($result.Lines | Where-Object { $_ -match '^broken\.ps1:\d+:\d+: ' }).Count | Should -Be 2
    }
}

Describe 'Invoke-PowerShellReviewEvidence AST evidence' {
    BeforeAll {
        $script:ast = Invoke-Evidence @('-Variable', 'params', '-Command', '*callee*', '-CalleeFile', 'callee.ps1', 'caller.ps1')
    }

    It 'prints command targets as node type and location only' {
        $script:ast.ExitCode | Should -Be 0
        $script:ast.Lines | Should -Contain 'call caller.ps1:11: target <StringConstantExpressionAst @11:3> matches -Command uses []; named []; splats [params]'
        $script:ast.Lines | Should -Contain 'call caller.ps1:12: target <VariableExpressionAst @12:3> computed uses [$Root]; named [<CommandParameterAst @12:9>]; splats []'
        $script:ast.Text | Should -Not -Match '\./callee\.ps1'
    }

    It 'prints a call-site parameter by name only when the callee declares it' {
        $script:ast.Lines | Should -Contain 'call caller.ps1:13: target <StringConstantExpressionAst @13:3> matches -Command uses []; named [DbName,<CommandParameterAst @13:31>]; splats []'
        $script:ast.Text | Should -Not -Match 'Password'
    }

    It 'prints values only when symbolic and withholds every literal' {
        $script:ast.Lines | Should -Contain 'param caller.ps1:2: $Root = <literal withheld>'
        $script:ast.Lines | Should -Contain 'param caller.ps1:3: $Count = <literal withheld>'
        $script:ast.Lines | Should -Contain "param caller.ps1:4: `$Name = 'ENV:DB_NAME'"
        $script:ast.Lines | Should -Contain 'param caller.ps1:5: $Plain = (none)'
        $script:ast.Text | Should -Not -Match 'literal-'
    }

    It 'prints keys and members by name only when the callee declares them' {
        $script:ast.Lines | Should -Contain 'write caller.ps1:7: whole variable; keys [DbName,Secret,<StringConstantExpressionAst @7:65>]; value (not rendered)'
        $script:ast.Lines | Should -Contain 'write caller.ps1:8: $params.Other; keys []; value <literal withheld>'
        $script:ast.Lines | Should -Contain 'write caller.ps1:9: $params[<StringConstantExpressionAst @9:9>]; keys []; value $Plain'
        $script:ast.Lines | Should -Contain 'write caller.ps1:10: $params.Add(<StringConstantExpressionAst @10:13>); keys []; value <literal withheld>'
        $script:ast.Text | Should -Not -Match 'Extra|Third|Fourth'
    }
}

Describe 'Invoke-PowerShellReviewEvidence file selection' {
    It 'excludes generated, ignored, untracked and non-PowerShell files with a reason and never reads them' {
        $result = Invoke-Evidence @('-Variable', 'x', 'callee.ps1', 'bin/generated.ps1', '.derived/ignored.ps1', 'untracked.ps1', 'notes.txt')

        $result.ExitCode | Should -Be 0
        $result.Lines | Should -Contain 'parser: ran (1 files, 0 errors)'
        $result.Lines | Should -Contain 'excluded: bin/generated.ps1 (generated (bin/obj))'
        $result.Lines | Should -Contain 'excluded: .derived/ignored.ps1 (not tracked)'
        $result.Lines | Should -Contain 'excluded: untracked.ps1 (not tracked)'
        $result.Lines | Should -Contain 'excluded: notes.txt (not PowerShell)'
        @($result.Lines | Where-Object { $_ -match '^(bin/generated|\.derived/ignored|untracked)\.ps1:' }).Count | Should -Be 0
    }

    It 'treats a differently cased spelling of a tracked file as not tracked, even beside the tracked one' {
        # On a case-sensitive file system the spelling is a separate, untracked file; elsewhere it
        # names the tracked file. Either way only the tracked spelling may pass.
        $variant = Join-Path $script:repo 'CALLER.ps1'
        $created = -not (Test-Path -LiteralPath $variant)
        if ($created) { Set-Content -LiteralPath $variant -Value 'function Get-Variant {' }
        try {
            $result = Invoke-Evidence @('-Variable', 'x', 'caller.ps1', 'CALLER.ps1')
        }
        finally {
            if ($created) { Remove-Item -LiteralPath $variant }
        }

        $result.ExitCode | Should -Be 0
        $result.Lines | Should -Contain 'excluded: CALLER.ps1 (not tracked)'
        $result.Lines | Should -Contain 'parser: ran (1 files, 0 errors)'
    }

    It 'never runs a reviewed file' {
        $result = Invoke-Evidence @('-Variable', 'x', '-Command', 'Set-Content', 'sentinel.ps1', 'sentinel.psm1')

        $result.ExitCode | Should -Be 0
        Test-Path -LiteralPath (Join-Path $script:repo 'executed.txt') | Should -BeFalse
        Test-Path -LiteralPath (Join-Path $script:repo 'executed-module.txt') | Should -BeFalse
    }

    It 'accepts an absolute path whose drive letter differs only in case' -Skip:(-not $IsWindows) {
        $path = Join-Path $script:repo 'caller.ps1'
        $drive = $path.Substring(0, 1)
        $swapped = if ($drive -ceq $drive.ToUpperInvariant()) { $drive.ToLowerInvariant() } else { $drive.ToUpperInvariant() }

        $result = Invoke-Evidence @('-Variable', 'x', ($swapped + $path.Substring(1)))

        $result.ExitCode | Should -Be 0
        $result.Lines[0] | Should -Be 'EVIDENCE COMPLETE'
        $result.Lines | Should -Contain 'parser: ran (1 files, 0 errors)'
    }

    It 'rejects <Name> before any check runs' -ForEach @(
        @{ Name = 'an absolute path outside the repository'; Arguments = @('-Variable', 'x', 'caller.ps1', '<outside>'); Reason = 'is outside the repository' }
        @{ Name = 'a relative path that leaves the repository'; Arguments = @('-Variable', 'x', 'caller.ps1', '../outside/x.ps1'); Reason = 'is outside the repository' }
        @{ Name = 'a path through a link'; Arguments = @('-Variable', 'x', 'caller.ps1', 'linked/x.ps1'); Reason = 'passes through a link' }
        @{ Name = 'a callee outside the repository'; Arguments = @('-Variable', 'x', '-CalleeFile', '../outside/x.ps1', 'caller.ps1'); Reason = '-CalleeFile' }
        @{ Name = 'an absolute path whose repository folder differs only in case'; Arguments = @('-Variable', 'x', 'caller.ps1', '<cased>'); Reason = 'is outside the repository' }
        @{ Name = 'a relative path into a differently cased sibling'; Arguments = @('-Variable', 'x', 'caller.ps1', '../REPO/caller.ps1'); Reason = 'is outside the repository' }
    ) {
        $resolvedArguments = @($Arguments | ForEach-Object {
                if ($_ -eq '<outside>') { Join-Path $script:outside 'x.ps1' }
                elseif ($_ -eq '<cased>') { Join-Path (Join-Path $script:root 'REPO') 'caller.ps1' }
                else { $_ }
            })
        $result = Invoke-Evidence $resolvedArguments

        $result.ExitCode | Should -Be 2
        $result.Lines[0] | Should -BeLike 'EVIDENCE NOT COLLECTED:*'
        $result.Text | Should -BeLike "*$Reason*"
        @($result.Lines | Where-Object { $_ -match '^(parser|ast|analyzer):' }).Count | Should -Be 0
    }
}

Describe 'Invoke-PowerShellReviewEvidence analyzer evidence' {
    It 'prints rule IDs and locations, never analyzer messages' {
        $result = Invoke-Evidence @('-Variable', 'x', 'aliased.ps1')

        $result.ExitCode | Should -Be 0
        $result.Lines | Should -Contain 'aliased.ps1:1:1 Warning PSAvoidUsingCmdletAliases'
        $result.Lines | Should -Contain "analyzer: ran (PSScriptAnalyzer $script:pinnedVersion asserted, 1 findings)"
        $result.Text | Should -Not -Match 'is an alias|literal-alias'
    }

    Context 'loaded-version assertion' {
        BeforeAll { Push-Location $script:root }
        AfterAll { Pop-Location }

        It 'reports a loaded-version mismatch after a successful import and runs no analysis' {
            Mock Import-Module {} -ParameterFilter { $Name -eq 'PSScriptAnalyzer' }
            # The body runs inside the entry point, where this file's script scope is not visible,
            # so the version is written into it.
            $loadedModule = [scriptblock]::Create("[pscustomobject]@{ Name = 'PSScriptAnalyzer'; Version = [version]'$script:mismatchedVersion' }")
            Mock Get-Module $loadedModule -ParameterFilter { $Name -eq 'PSScriptAnalyzer' }
            Mock Invoke-ScriptAnalyzer {}

            $result = Invoke-EvidenceInProcess @{ Variable = 'x' } @('aliased.ps1')

            $result.ExitCode | Should -Be 3
            $result.Lines[0] | Should -Be 'EVIDENCE INCOMPLETE: analyzer'
            $result.Lines | Should -Contain "analyzer: failed (version mismatch: loaded $script:mismatchedVersion, pinned $script:pinnedVersion)"
            $result.Text | Should -Not -Match 'PSAvoidUsingCmdletAliases'
            Should -Invoke Invoke-ScriptAnalyzer -Times 0 -Exactly
        }

        It 'reports an import failure and runs no analysis' {
            Mock Import-Module { throw [System.IO.FileNotFoundException]::new('module not found') } -ParameterFilter { $Name -eq 'PSScriptAnalyzer' }
            Mock Invoke-ScriptAnalyzer {}

            $result = Invoke-EvidenceInProcess @{ Variable = 'x' } @('aliased.ps1')

            $result.ExitCode | Should -Be 3
            $result.Lines[0] | Should -Be 'EVIDENCE INCOMPLETE: analyzer'
            $result.Lines | Should -Contain 'analyzer: failed (import: FileNotFoundException)'
            $result.Text | Should -Not -Match 'module not found'
            Should -Invoke Invoke-ScriptAnalyzer -Times 0 -Exactly
        }

        It 'reports a single-token <Stage> failure by exception type, never by its message' -ForEach @(
            @{ Stage = 'import'; Token = 'importleaktoken' }
            @{ Stage = 'execution'; Token = 'executionleaktoken' }
        ) {
            # A thrown single-token message becomes the error ID, so an ID-shaped filter would print it.
            if ($Stage -eq 'import') {
                Mock Import-Module { throw 'importleaktoken' } -ParameterFilter { $Name -eq 'PSScriptAnalyzer' }
            }
            else {
                Mock Invoke-ScriptAnalyzer { throw 'executionleaktoken' }
            }

            $result = Invoke-EvidenceInProcess @{ Variable = 'x' } @('aliased.ps1')

            $result.ExitCode | Should -Be 3
            $result.Lines | Should -Contain "analyzer: failed (${Stage}: RuntimeException)"
            $result.Text | Should -Not -Match $Token
        }

        It 'reports an analyzer execution error as incomplete and keeps the parser and AST evidence' {
            Mock Invoke-ScriptAnalyzer { throw [System.InvalidOperationException]::new('analyzer broke') }

            $result = Invoke-EvidenceInProcess @{ Variable = 'params' } @('broken.ps1', 'caller.ps1')

            $result.ExitCode | Should -Be 3
            $result.Lines[0] | Should -Be 'EVIDENCE INCOMPLETE: analyzer'
            $result.Lines | Should -Contain 'analyzer: failed (execution: InvalidOperationException)'
            @($result.Lines | Where-Object { $_ -match '^broken\.ps1:\d+:\d+: \w+$' }).Count | Should -Be 2
            @($result.Lines | Where-Object { $_ -like 'write caller.ps1:*' }).Count | Should -BeGreaterThan 0
            $result.Text | Should -Not -Match 'analyzer broke'
        }
    }
}

Describe 'Invoke-PowerShellReviewEvidence status contract and command binding' {
    It 'is complete with parse errors and analyzer findings present' {
        $result = Invoke-Evidence @('-Variable', 'x', 'broken.ps1', 'aliased.ps1')

        $result.ExitCode | Should -Be 0
        $result.Lines[0] | Should -Be 'EVIDENCE COMPLETE'
        $result.Lines | Should -Contain 'parser: ran (2 files, 2 errors)'
        $result.Lines | Should -Contain 'aliased.ps1:1:1 Warning PSAvoidUsingCmdletAliases'
    }

    It 'is incomplete when no trace is given' {
        $result = Invoke-Evidence @('caller.ps1')

        $result.ExitCode | Should -Be 3
        $result.Lines[0] | Should -Be 'EVIDENCE INCOMPLETE: ast'
        $result.Lines | Should -Contain 'ast: skipped (no trace)'
        $result.Lines | Should -Contain 'parser: ran (1 files, 0 errors)'
    }

    It 'binds every file, including a quoted path with spaces, and scalar trace options' {
        $result = Invoke-Evidence @('-Variable', 'params', '-Command', '*callee*', '-CalleeFile', 'callee.ps1', 'caller.ps1', 'dir with space/b.ps1')

        $result.ExitCode | Should -Be 0
        # Two affected files and the callee, which is parsed but not analyzed.
        $result.Lines | Should -Contain 'parser: ran (3 files, 0 errors)'
        $result.Lines | Should -Contain 'ast: ran (trace: -Variable params, -Command *callee*, -CalleeFile callee.ps1)'
        $result.Lines | Should -Contain 'param dir with space/b.ps1:1: $Value = (none)'
    }

    It 'rejects <Name> with exit 2 before any check, even beside a valid file' -ForEach @(
        @{ Name = 'a stray token'; Arguments = @('-Variable', 'params', 'caller.ps1', 'stray') }
        @{ Name = 'a misspelled option'; Arguments = @('-Varible', 'params', 'caller.ps1') }
        @{ Name = 'no file'; Arguments = @('-Variable', 'params') }
    ) {
        $result = Invoke-Evidence $Arguments

        $result.ExitCode | Should -Be 2
        $result.Lines[0] | Should -BeLike 'EVIDENCE NOT COLLECTED:*'
        @($result.Lines | Where-Object { $_ -match '^(parser|ast|analyzer):' }).Count | Should -Be 0
    }
}
