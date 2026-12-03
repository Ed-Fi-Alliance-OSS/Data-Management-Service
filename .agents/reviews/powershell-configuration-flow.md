# PowerShell Configuration-Flow Review

Use this procedure when a change modifies, or the reviewed behavior depends on, any of:

- PowerShell source (`*.ps1`, `*.psm1`, `*.psd1`);
- Docker Compose files or `.env*` files that PowerShell entry points compose or read
  (`eng/docker-compose/`);
- database-template packages (`eng/DatabaseTemplates/`) or the workflows that build, publish, or
  promote them (`.github/workflows/*Template*.yml`, `build-*-template.yml`).

Parser checks, PSScriptAnalyzer, Pester, and text search can all pass while a value never reaches
the consumer that needs it. This review follows each relevant value from its source to its final
consumer and checks it against the invariants below.

## 1. Map the Affected Surface

List the changed files, their callers and callees (found through the AST, not text search), the
environment and Compose inputs, workflow inputs, package and template identities, and the final
consumers: Configuration Service (CMS), DMS, OpenIddict or Keycloak setup, database creation, and
package publication.
Include this affected-surface list in the report, with file paths for the callers, callees, and
inputs you examined.

## 2. Collect Mechanical Evidence

These checks support the review. Passing them is not a verdict. Their output carries rule or
error IDs and locations only: parser and analyzer messages can quote source text, including a
credential, so the snippets below never print them.

**Collect the evidence with the repository's entry point when it is trusted.** One call runs the
parser, the AST queries below for one trace, and the pinned PSScriptAnalyzer, under this section's
output rules. Give the options first and the affected files last; trace another variable or
command with another call:

```powershell
pwsh -NoProfile -File eng/Invoke-PowerShellReviewEvidence.ps1 -Variable callerVariable -Command '*callee-name*' -CalleeFile path/to/callee.ps1 path/to/changed.ps1 path/to/caller.psm1
```

Its output starts with `EVIDENCE COMPLETE` (exit 0), `EVIDENCE INCOMPLETE: <checks>` (exit 3: no
trace was given or the analyzer failed), or `EVIDENCE NOT COLLECTED: <reason>` (exit 2: no check
ran). Run it only when it and its version pin match the base of the entire reviewed diff (the merge
base with the target branch; for a single commit, its parent), uncommitted edits included:

```powershell
$base = '<base>'   # the base of the entire reviewed diff: git merge-base HEAD <target-branch>, or HEAD~1 for one commit
$trusted = $true
foreach ($file in 'eng/Invoke-PowerShellReviewEvidence.ps1', 'eng/RequiredResources.psd1') {
    git cat-file -e "${base}:$file" 2>$null
    if ($LASTEXITCODE -ne 0) { $trusted = $false } }
git diff --quiet $base -- eng/Invoke-PowerShellReviewEvidence.ps1 eng/RequiredResources.psd1
if ($LASTEXITCODE -ne 0) { $trusted = $false }
"evidence entry point trusted: $trusted"
```

Otherwise run the snippets below inline, taken from this guide at the base
(`git show <base>:.agents/reviews/powershell-configuration-flow.md`) with the version pinned in the
base's `eng/RequiredResources.psd1`, and say so. If the base has no guide or no pin, start the
report with `REVIEW INCOMPLETE: no trusted evidence entry point or guide at <base>`. The snippets
also define what the entry point runs.

**Parse and keep the errors.** Never pass `[ref]$null` for the error list.

```powershell
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Resolve-Path $path).Path, [ref]$tokens, [ref]$errors)
$errors | ForEach-Object { '{0}:{1}:{2}: {3}' -f $path, $_.Extent.StartLineNumber, $_.Extent.StartColumnNumber, $_.ErrorId }
```

**Prove structure with the AST.** `rg` finds candidates; it is not evidence. Claims about scope,
assignment, forwarding, arguments, and consumers need AST evidence. These queries are starting
points; run them in the session that produced `$ast`, after setting the three placeholders. They
print source text only when it is symbolic: a variable reference, an `ENV:NAME` sentinel, or a
parameter name that the callee in `$calleeFile` declares. Every other value, numbers included,
prints as `<literal withheld>`. Every other key or member at any depth, call-site parameter
name, and command target prints as its AST node type and location; a target also lists the
variables it uses and whether it matched `$command`. Read those locations in the source when the
claim needs them.

```powershell
$L = 'System.Management.Automation.Language'
$command = '*callee-name*'      # script, function, or cmdlet whose call sites you trace
$variable = 'callerVariable'    # variable, without '$', whose writes and splats you trace
$calleeFile = 'path/to/callee.ps1'   # script that receives the splat (for a function, use its body's ParamBlock)
$calleeTokens = $null; $calleeErrors = $null; $calleeParameters = @()
if (Test-Path -LiteralPath $calleeFile) {
    $calleeAst = [System.Management.Automation.Language.Parser]::ParseFile(
        (Resolve-Path $calleeFile).Path, [ref]$calleeTokens, [ref]$calleeErrors)
    $calleeErrors | ForEach-Object { '{0}:{1}:{2}: {3}' -f $calleeFile, $_.Extent.StartLineNumber, $_.Extent.StartColumnNumber, $_.ErrorId }
    $calleeParameters = @($calleeAst.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
}
$show = { param($e)    # a value: a variable reference or ENV: sentinel, else withheld
    if ($null -eq $e) { return '(none)' }
    $symbolic = $e -is "$L.VariableExpressionAst" -or
        ($e -is "$L.StringConstantExpressionAst" -and $e.Value -match '^ENV:[A-Za-z_]\w*$')
    if ($symbolic) { $e.Extent.Text } else { '<literal withheld>' } }
$at = { param($e) if ($null -eq $e) { '(none)' } else { '<{0} @{1}:{2}>' -f $e.GetType().Name, $e.Extent.StartLineNumber, $e.Extent.StartColumnNumber } }
$key = { param($e)     # a splat key: its name only when the callee declares it, else its node type and location
    if ($e -is "$L.StringConstantExpressionAst" -and $e.Value -in $calleeParameters) { $e.Value }
    elseif ($e -is "$L.VariableExpressionAst") { $e.Extent.Text } else { & $at $e } }
$written = { param($e) # $x, $x.Key, $x[key] at any depth; every key or member goes through $key
    if ($e -is "$L.ConvertExpressionAst") { & $written $e.Child }
    elseif ($e -is "$L.VariableExpressionAst") { $e.Extent.Text }
    elseif ($e -is "$L.MemberExpressionAst") { '{0}.{1}' -f (& $written $e.Expression), (& $key $e.Member) }
    elseif ($e -is "$L.IndexExpressionAst") { '{0}[{1}]' -f (& $written $e.Target), (& $key $e.Index) }
    else { & $at $e } }
$root = { param($e)    # the variable under $x.Key, $x['Key'], or [type]$x
    while ($e -and $e -isnot "$L.VariableExpressionAst") {
        $e = if ($e -is "$L.MemberExpressionAst") { $e.Expression } elseif ($e -is "$L.IndexExpressionAst") { $e.Target }
            elseif ($e -is "$L.ConvertExpressionAst") { $e.Child } else { $null } }
    $e }
$value = { param($s)   # the expression on the right of an assignment
    if ($s -is "$L.PipelineAst" -and $s.PipelineElements.Count -eq 1) { $s = $s.PipelineElements[0] }
    if ($s -is "$L.CommandExpressionAst") { $s.Expression } else { $s } }
# Call sites: the command by name, every invocation that splats $variable, and every invocation
# with a computed target (& $path, & "$root/$name"). Trace a computed target as a value (sections 3-5).
$ast.FindAll({ param($n) $n -is "$L.CommandAst" -and (
        $n.GetCommandName() -like $command -or
        ($null -eq $n.GetCommandName() -and $n.InvocationOperator -ne 'Unknown') -or
        @($n.CommandElements | Where-Object { $_ -is "$L.VariableExpressionAst" -and $_.Splatted -and $_.VariablePath.UserPath -eq $variable }).Count) }, $true) |
    ForEach-Object { [pscustomobject]@{
        Line   = $_.Extent.StartLineNumber
        Target = '{0}{1} uses [{2}]' -f (& $at $_.CommandElements[0]),
            $(if ($_.GetCommandName() -like $command) { ' matches $command' } elseif ($null -eq $_.GetCommandName()) { ' computed' } else { '' }),
            (@($_.CommandElements[0].FindAll({ param($v) $v -is "$L.VariableExpressionAst" }, $true) |
                ForEach-Object { '$' + $_.VariablePath.UserPath }) -join ',')
        Named  = @($_.CommandElements | Where-Object { $_ -is "$L.CommandParameterAst" } |
            ForEach-Object { if ($_.ParameterName -in $calleeParameters) { $_.ParameterName } else { & $at $_ } }) -join ','
        Splats = @($_.CommandElements | Where-Object { $_ -is "$L.VariableExpressionAst" -and $_.Splatted } | ForEach-Object { $_.VariablePath.UserPath }) -join ','
    } } | Format-List
# Declared parameters and their defaults (for a function, use its body's ParamBlock).
$ast.ParamBlock.Parameters | ForEach-Object {
    '{0} = {1}' -f $_.Name, (& $show $_.DefaultValue) }
# Every write to $variable: whole assignments (with each hashtable branch's key set), member and
# index writes ($x.Key = ..., $x['Key'] = ...), and Add or Remove calls.
$ast.FindAll({ param($n)
        ($n -is "$L.AssignmentStatementAst" -and (& $root $n.Left).VariablePath.UserPath -eq $variable) -or
        ($n -is "$L.InvokeMemberExpressionAst" -and $n.Member.Value -in 'Add', 'Remove' -and (& $root $n.Expression).VariablePath.UserPath -eq $variable) }, $true) |
    ForEach-Object {
        $call = $_ -is "$L.InvokeMemberExpressionAst"
        $whole = -not $call -and $_.Left -is "$L.VariableExpressionAst"
        [pscustomobject]@{
            Line  = $_.Extent.StartLineNumber
            Write = if ($call) { '{0}.{1}({2})' -f (& $written $_.Expression), $_.Member.Value, (& $key @($_.Arguments)[0]) }
                elseif ($whole) { 'whole variable' } else { & $written $_.Left }
            Keys  = if ($whole) { @($_.Right.FindAll({ param($h) $h -is "$L.HashtableAst" }, $true) |
                    ForEach-Object { @($_.KeyValuePairs | ForEach-Object { & $key $_.Item1 }) -join ',' }) -join ' | ' } else { '' }
            Value = if ($call) { & $show @($_.Arguments)[1] } elseif ($whole) { '(see Keys)' } else { & $show (& $value $_.Right) }
        } } | Format-List
```

The queries do not follow a hashtable passed into or returned from a function, or a target built
at run time; trace those as values (sections 3-5). The AST proves PowerShell structure only. For
Compose interpolation, env files, workflow YAML, and runtime configuration, quote the lines and
name the rule that governs them; quote a line that holds a credential with the value replaced by
its key name.

**Run the pinned PSScriptAnalyzer on Git-tracked source.** Use the version in
[`eng/RequiredResources.psd1`](../../eng/RequiredResources.psd1) and the rule split from
[`eng/Invoke-StagedPowerShellAnalysis.ps1`](../../eng/Invoke-StagedPowerShellAnalysis.ps1), in one
session, from the repository root. Call the analyzer directly rather than through that runner,
which prints each finding's message:

```powershell
$affectedFiles = @('path/to/changed.ps1', 'path/to/caller.psm1')   # changed files plus AST-derived callers and callees
if ($affectedFiles.Count -eq 0) { throw 'Set $affectedFiles to the affected surface first.' }
Import-Module PSScriptAnalyzer -RequiredVersion 1.25.0 -ErrorAction Stop
if ((Get-Module PSScriptAnalyzer).Version -ne [version]'1.25.0') { throw 'PSScriptAnalyzer 1.25.0 is required.' }
$files = @(git ls-files -- $affectedFiles | Where-Object { $_ -match '\.ps(1|m1|d1)$' -and $_ -notmatch '(^|/)(bin|obj)/' })
if ($files.Count -eq 0) { throw 'No Git-tracked PowerShell files in $affectedFiles.' }
$split = 'PSProvideCommentHelp', 'PSReservedCmdletChar'   # run separately, as the runner does
$analyzerErrors = @()
$records = foreach ($f in $files) {
    Invoke-ScriptAnalyzer -Path $f -ExcludeRule $split -ErrorAction SilentlyContinue -ErrorVariable +analyzerErrors
    foreach ($rule in $split) { Invoke-ScriptAnalyzer -Path $f -IncludeRule $rule -ErrorAction SilentlyContinue -ErrorVariable +analyzerErrors } }
$found = @($records | ForEach-Object { '{0}:{1}:{2} {3} {4}' -f (Resolve-Path -Relative $_.ScriptPath), $_.Line, $_.Column, $_.Severity, $_.RuleName } | Sort-Object -Unique)
$found
$analyzerErrors | ForEach-Object { 'analyzer error: {0}' -f $_.FullyQualifiedErrorId }
'{0} finding(s), {1} analyzer error(s), {2} file(s)' -f $found.Count, @($analyzerErrors).Count, $files.Count
```

`git ls-files` keeps ignored output out (`.derived/`, `.bootstrap*/`, `artifacts/`, `.packages/`,
test results), and the filter skips `bin/` and `obj/`. Do not cite or analyze generated or
ignored files unless the change produces them and their content is the subject of the claim; say
so when it is. CI's analyzer settings live in an external workflow and may differ.

**Attempt every applicable check and report the outcome.** Set the snippet placeholders. Before
the findings, give one line each for parsing with captured errors, AST evidence for structural
claims, pinned PSScriptAnalyzer with the loaded-version check, and keys-only listing when `.env`
files are on the traced path. Preserve the guide's output rules when adapting AST queries. Mark
each check `ran`, `refused` (brief redacted reason), or `failed` (error ID if available). If a
required check was skipped, refused, or failed to complete, start the report with
`REVIEW INCOMPLETE: <check>`. Structural claims still require AST evidence. Use `GetCommandName()`
for matching. When reporting a command target, use the guide's renderer to print its AST node type
and source location. When the entry point ran, cite its status lines for the first three checks;
a check it reports as skipped or failed is `failed` here unless another call supplied it.

## 3. Definition and Value Pass

For each value that selects a database, engine, endpoint, credential key, package, or Data
Standard, record its declaration and default, every assignment and reassignment, derived values,
environment reads (`$env:`, `Env:`, `ENV:NAME` parameter sentinels, env-file keys), hashtable and
splat entries, return values, and fallbacks.

## 4. Use and Consumer Pass

- **Forwarding is path-specific.** For each callee on the reviewed path whose behavior depends on
  the value, show that it receives the value by name or through a splat. When a splat omits a key,
  the callee uses its own default; confirm that default is correct on this path.
- **Guards.** Confirm each guard runs before the work it protects.
- **Final consumer.** Follow the value through environment and Compose output, connection-string
  construction, container settings, setup scripts, and package metadata.

## 5. Trace String-Backed Configuration

Keep tracing after a value leaves a PowerShell variable:

- `${VAR}`, `${VAR:-default}`, and nested defaults. Compose reads an `--env-file` top to bottom: a
  reference sees an ambient value or an earlier declaration only. Duplicate keys matter, and
  single-quoted values are literal.
- `ENV:NAME` sentinels and `$env:` reads; an ambient value wins over the file under Compose
  precedence.
- Hashtable, object, and JSON properties.
- Connection-string fields for each engine: SQL Server `Server`/`Data Source`/`Address`/`Addr`/
  `Network Address` and `Database`/`Initial Catalog`; PostgreSQL `Host`/`Server`, `Port`, and
  `Database`/`DB`. Check every database and host key present, not only the first, and read host
  and port by the engine's provider rules (SQL Server `host,port` or `host\instance`; PostgreSQL
  a separate `Port`).
- Engine, Data Standard, package name and version, `SCHEMA_PACKAGES`, and template identity.

When a value feeds a safety, identity, or target decision, its effective value, after any
legitimate `:-` default applies, must be resolved and non-blank; a missing, blank, or cyclic
effective value is a defect. Elsewhere, a Compose default can be legitimate.

## 6. Never Resolve Secrets

Trace symbolically. Do not run the scripts under review, `docker compose config`, or anything else
to learn a value. The evidence entry point is not a script under review when the trust check in
section 2 passes. Do not print env files whole; list keys and reference names instead:

```powershell
Select-String -Path $envFile -Pattern '^\s*(?:export\s+)?([A-Za-z_]\w*)\s*=' |
    ForEach-Object { $_.Matches[0].Groups[1].Value }
```

Refer to credentials only by key name, in console output and in findings.

## 7. Check Invariants at the Final Consumer

| ID | Invariant |
|---|---|
| I1 | With the self-contained identity provider, OpenIddict initialization and client registration target the same effective database endpoint (host or instance, port, and database) as the CMS connection string: the selected datastore database in shared mode, or the dedicated CMS database when an entry point selects separate mode. |
| I2 | Database-only startup does not load or activate the bootstrap workspace, identity, CMS, or application Compose files; teardown keeps its cleanup. |
| I3 | MSSQL environment composition, and anything registered in CMS for an MSSQL build, carries no PostgreSQL-shaped database configuration. |
| I4 | A reference that feeds a safety, identity, or target decision is fully resolved, failing closed when missing, blank, or cyclic, before that decision. |
| I5 | Database engine, Data Standard, environment file, `SCHEMA_PACKAGES`, package identity, and recorded workspace package identity agree across inputs and entry points. |
| I6 | Local and published startup and teardown paths preserve the same contract, except for documented intentional differences. |
| I7 | A value an entry point accepts reaches every callee whose behavior on that path depends on it. |

## 8. State the Relevant Operating Modes

Say which of these apply and why; skip the rest explicitly instead of running every permutation:
PostgreSQL or SQL Server; shared or separate CMS database; self-contained or Keycloak identity;
Minimal or Populated template; Data Standard version; local or published startup; normal,
database-only, or teardown; fresh or reused bootstrap workspace; and, for workflows, pull request,
manual, `main` push, tag, or stable-release events.

## 9. Report Findings

**Check each finding's evidence before reporting it.** Open the line where the value is actually
used and cite it in `Consumer`. Include the AST output that shows the call, assignment, or argument
the PowerShell claim rests on; a query that ran but does not show it is not evidence. Quote the
relevant expression for each env, Compose, or workflow hop needed to establish the impact, with any
credential value replaced by its key name. If you cannot show a required step, report the finding
as unconfirmed and name the missing step.

Report a finding only when it has an impact in a supported mode: a wrong value at a consumer, a
forbidden operation, a hang, or a missing or misleading failure. Use this shape:

```text
Severity: Critical | High | Medium | Low
Invariant: I<n> (or the contract violated)
Source: file:line and the symbolic expression
Path: each hop as file:line, marked AST or quoted-line evidence
Consumer: final consumer or forbidden operation, file:line
Modes: affected operating modes
Evidence: parser/AST output or quoted lines
Tests: the Pester test that covers this, or "none"
Correction: the smallest change that restores the invariant
```

When a request requires each finding to start with a marker such as `FINDING:`, put all nine
labeled fields on that line, separated by ` | `.

Severity: **Critical**, a value silently reaches the wrong consumer, or a secret is exposed.
**High**, a supported mode fails or misconfigures without a clear diagnostic, or a wrong
artifact can be published. **Medium**, an edge combination, or a test gap on a critical
invariant. **Low**, diagnostics or maintainability.
