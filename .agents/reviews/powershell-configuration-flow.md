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

## 2. Collect Mechanical Evidence

These checks support the review. Passing them is not a verdict.

**Parse and keep the errors.** Never pass `[ref]$null` for the error list.

```powershell
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Resolve-Path $path).Path, [ref]$tokens, [ref]$errors)
$errors | ForEach-Object { '{0}:{1}: {2}' -f $path, $_.Extent.StartLineNumber, $_.Message }
```

**Prove structure with the AST.** `rg` finds candidates; it is not evidence. Claims about scope,
assignment, forwarding, arguments, and consumers need AST evidence. Run these queries in the
session that produced `$ast`, after setting the two placeholders:

```powershell
$L = 'System.Management.Automation.Language'
$command = '*callee-name*'          # the script, function, or cmdlet whose call sites you trace
$variable = '$callerVariable'       # the variable whose assignments you trace (for example, a splat)
# Call sites of a command, with the named parameters and splats each one passes.
$ast.FindAll({ param($n) $n -is "$L.CommandAst" -and $n.GetCommandName() -like $command }, $true) |
    ForEach-Object { [pscustomobject]@{
        Line   = $_.Extent.StartLineNumber
        Named  = @($_.CommandElements | Where-Object { $_ -is "$L.CommandParameterAst" } | ForEach-Object ParameterName) -join ','
        Splats = @($_.CommandElements | Where-Object { $_ -is "$L.VariableExpressionAst" -and $_.Splatted } | ForEach-Object { $_.VariablePath.UserPath }) -join ','
    } } | Format-List
# Declared parameters and their defaults. Credential-named parameters are withheld, and
# credential-shaped fields inside any other default (for example Password=...) are masked.
$ast.ParamBlock.Parameters | ForEach-Object {
    $default = if ($_.Name.VariablePath.UserPath -match '(?i)pass|pwd|secret|token|credential|key$') { '<withheld>' }
        else { [string]$_.DefaultValue -replace '(?i)\b(password|pwd|secret|token|[a-z]*key)\s*=\s*[^;''"]*', '$1=<withheld>' }
    '{0} = {1}' -f $_.Name, $default }
# Every assignment to a variable, and the key set of each hashtable it can hold (one set per branch).
$ast.FindAll({ param($n) $n -is "$L.AssignmentStatementAst" -and $n.Left.Extent.Text -eq $variable }, $true) |
    ForEach-Object { [pscustomobject]@{
        Line = $_.Extent.StartLineNumber
        Keys = @($_.Right.FindAll({ param($h) $h -is "$L.HashtableAst" }, $true) |
            ForEach-Object { @($_.KeyValuePairs | ForEach-Object { $_.Item1.Extent.Text }) -join ',' }) -join ' | '
    } } | Format-List
```

The AST proves PowerShell structure only. For Compose interpolation, env files, workflow YAML,
and runtime configuration, quote the lines and name the rule that governs them.

**Run the pinned PSScriptAnalyzer on Git-tracked source.** Use the version in
[`eng/RequiredResources.psd1`](../../eng/RequiredResources.psd1) and the repository runner
[`eng/Invoke-StagedPowerShellAnalysis.ps1`](../../eng/Invoke-StagedPowerShellAnalysis.ps1), in one
session, from the repository root:

```powershell
$affectedFiles = @('path/to/changed.ps1', 'path/to/caller.psm1')   # changed files plus AST-derived callers and callees
if ($affectedFiles.Count -eq 0) { throw 'Set $affectedFiles to the affected surface first.' }
Import-Module PSScriptAnalyzer -RequiredVersion 1.25.0 -ErrorAction Stop
if ((Get-Module PSScriptAnalyzer).Version -ne [version]'1.25.0') { throw 'PSScriptAnalyzer 1.25.0 is required.' }
$files = @(git ls-files -- $affectedFiles | Where-Object { $_ -match '\.ps(1|m1|d1)$' })
if ($files.Count -eq 0) { throw 'No Git-tracked PowerShell files in $affectedFiles.' }
& ./eng/Invoke-StagedPowerShellAnalysis.ps1 @files
```

`git ls-files` keeps ignored output out (`.derived/`, `.bootstrap*/`, `artifacts/`, `.packages/`,
test results), and the runner skips `bin/` and `obj/`. Do not cite or analyze generated or
ignored files unless the change produces them and their content is the subject of the claim; say
so when it is. CI's analyzer settings live in an external workflow and may differ.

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
to learn a value. Do not print env files whole; list keys and reference names instead:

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

Severity: **Critical**, a value silently reaches the wrong consumer, or a secret is exposed.
**High**, a supported mode fails or misconfigures without a clear diagnostic, or a wrong
artifact can be published. **Medium**, an edge combination, or a test gap on a critical
invariant. **Low**, diagnostics or maintainability.
