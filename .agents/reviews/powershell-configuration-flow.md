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

List the changed files, their callers and callees (text search locates the candidates; AST
evidence confirms each structural claim), the environment and Compose inputs, workflow inputs,
package and template identities, and the final consumers: Configuration Service (CMS), DMS,
OpenIddict or Keycloak setup, database creation, and package publication.
Include this affected-surface list in the report, with file paths for the callers, callees, and
inputs you examined.

## 2. Collect Mechanical Evidence

These checks support the review. Passing them is not a verdict. Their output carries rule or
error IDs and locations only: parser and analyzer messages can quote source text, including a
credential, so the evidence never prints them.

**Collect the evidence with the repository's entry point when it is trusted.** One call runs the
parser, the AST queries for one trace, and the pinned PSScriptAnalyzer, under this section's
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

Otherwise do not run the working-tree entry point. Collect the same evidence read-only with the
manual recipe below, following this guide at the base
(`git show <base>:.agents/reviews/powershell-configuration-flow.md`) and the version pinned in the
base's `eng/RequiredResources.psd1`, and say so. If the base has no guide or no pin, start the
report with `REVIEW INCOMPLETE: no trusted evidence entry point; <missing> missing at <base>`,
where `<missing>` names the guide, the version pin, or both.

**Manual recipe.** From the repository root, with the stock PowerShell parser and the pinned
PSScriptAnalyzer only:

1. **Inputs.** Keep the affected files that `git ls-files` lists, that have a `.ps1`, `.psm1`, or
   `.psd1` extension, and that are outside `bin/` and `obj/`.
2. **Parser.** Parse each file with
   `[System.Management.Automation.Language.Parser]::ParseFile`, passing variables for the tokens
   and the errors; never pass `[ref]$null` for the error list. Report each error as
   `path:line:column: ErrorId`.
3. **AST.** `rg` finds candidates; it is not evidence. Claims about scope, assignment,
   forwarding, arguments, and consumers need the AST nodes they rest on: the call site
   (`CommandAst`), its named arguments and splats, the declared parameters and defaults, and each
   assignment, member or index write, and `Add` or `Remove` call on the traced variable.
4. **Analyzer.** Import PSScriptAnalyzer with `-RequiredVersion` set to the version in the trusted
   base's [`eng/RequiredResources.psd1`](../../eng/RequiredResources.psd1), and confirm that the loaded
   module has exactly that version before analyzing. Call `Invoke-ScriptAnalyzer` directly on each
   file with the rule split from
   [`eng/Invoke-StagedPowerShellAnalysis.ps1`](../../eng/Invoke-StagedPowerShellAnalysis.ps1)
   rather than through that runner, which prints each finding's message. Report each record as
   `path:line:column Severity RuleName`.

**Output rules, for the entry point and the recipe alike.** Print IDs, locations, and symbolic
AST evidence only. A value prints only as a variable reference or an `ENV:NAME` sentinel; every
other value, numbers included, prints as `<literal withheld>`. A key or member at any depth, or a
call-site parameter name, prints by name only when the callee declares it. Every other key,
member, and parameter name, and every command target, prints as its AST node type and location;
read those locations in the source when the claim needs them. A failed analyzer import, a
version mismatch, or an analyzer execution error leaves the analyzer evidence incomplete; report
it by exception type, never by message.

The entry point lists script-level parameters and defaults only, and prints a call or splat
parameter name only when the `-CalleeFile`'s top-level `param()` declares it. To verify a call to a
function in a script or module, inspect that function's declaration (its signature parameters or
its body `param()`) with the stock AST. A whole-variable `write` line shows the hashtable keys
only; to prove that a key receives a particular value, inspect that pair's value node with the
stock AST. Do the same focused inspection whenever the entry point's output lacks the node a
structural claim needs, under the output rules above. If the claim still cannot be shown, report
it as unconfirmed (section 9).

The AST queries do not follow a hashtable passed into or returned from a function, or a target
built at run time; trace those as values (sections 3-5). The AST proves PowerShell structure
only. For Compose interpolation, env files, workflow YAML, and runtime configuration, quote the
lines and name the rule that governs them; quote a line that holds a credential with the value
replaced by its key name.

`git ls-files` keeps ignored output out (`.derived/`, `.bootstrap*/`, `artifacts/`, `.packages/`,
test results), and the input filter skips `bin/` and `obj/`. Do not cite or analyze generated or
ignored files unless the change produces them and their content is the subject of the claim; say
so when it is. CI's analyzer settings live in an external workflow and may differ.

**Attempt every applicable check and report the outcome.** Before the findings, give one line
each for parsing with captured errors, AST evidence for structural claims, pinned
PSScriptAnalyzer with the loaded-version check, and keys-only listing when `.env` files are on the
traced path. Keep to the output rules above. Mark each check `ran`, `refused` (brief redacted
reason), or `failed` (error ID if available). If a required check was skipped, refused, or failed
to complete, start the report with `REVIEW INCOMPLETE: <check>`. Structural claims still require
AST evidence. Use `GetCommandName()` for matching. When reporting a command target, print its AST
node type and source location. When the entry point ran, cite its status lines for the first
three checks; a check it reports as skipped or failed is `failed` here unless another call
supplied it.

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
