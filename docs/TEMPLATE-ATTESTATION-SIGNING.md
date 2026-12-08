# Template Attestation Signing

`-RestoreTemplate` on the bootstrap scripts and the Configuration Service's template provisioning restore a database-template package only when a producer they trust has signed it.
This page covers how that trust works, how to sign and publish your own templates, and how the Ed-Fi Alliance's CI signs the templates it publishes.

- [How restore trusts a template](#how-restore-trusts-a-template) is for everyone.
- [Signing and publishing your own templates](#signing-and-publishing-your-own-templates) is for anyone who builds templates from their own data, for their own use or to share.
- [Ed-Fi CI signing](#ed-fi-ci-signing) is for Ed-Fi release maintainers and repository administrators.

Restoring a template by hand (`psql` or `RESTORE DATABASE`) does not involve any of this.

## How restore trusts a template

- A **producer** is a named signer with one or more ECDSA P-256 public keys, listed in a trust policy.
- An **attestation** is a JSON document signed with a producer's private key.
  It binds the SHA-256 of the exact template `.nupkg` bytes, the package ID and version, and the producer's name.
  Its file name is the package's file name plus `.attestation.json`: `<PackageId>.<Version>.nupkg.attestation.json`.
- Restore refuses a package when its attestation is missing, when the package bytes differ from what was signed, or when the signing key is not in the trust policy.
  There is no unsigned mode.
- A trusted producer can sign any package ID.
  Trust a producer only if you would accept any template it signs.

The bootstrap scripts read the tracked `eng/docker-compose/template-trust-policy.json` and the git-ignored `eng/docker-compose/template-trust-policy.local.json` overlay.
Producer names must be unique across the two files.
The Configuration Service reads the one file that `DmsDataStoreProvisioning:TrustPolicyPath` names; see [Template package trust](OPERATIONS.md#template-package-trust).

The bootstrap scripts find the package and its attestation in one of three places:

| Source | How to select it | Where the attestation is |
| --- | --- | --- |
| A NuGet v3 feed | `DATABASE_TEMPLATE_FEED_URL` is the feed's service index URL. The default is the Ed-Fi feed | In a companion package, `<PackageId>.Attestation`, at the template's version, because feeds serve only `.nupkg` files |
| A directory feed | `DATABASE_TEMPLATE_FEED_URL` is a folder path or a `file://` URL | Beside the package in the same folder |
| A package directory | `-PackageDirectory <path>`, for a folder that holds exactly one template `.nupkg` | Beside the package in the same folder |

A restore from a feed or a directory feed also needs `DATABASE_TEMPLATE_NUGET_VERSION`; it never picks the latest version on its own.
The bootstrap scripts read a NuGet feed anonymously and send no credentials.

## Signing and publishing your own templates

An organization can build templates from its own data, sign them with its own key, and publish them for itself or for others.
Consumers then trust the organization's producer, the same way they trust the Ed-Fi one.

### 1. Choose a package ID

Restore derives the package ID from `DATABASE_TEMPLATE_PACKAGE`, and accepts only IDs of the form `<Prefix>.<Kind>.Template.<Engine>.<DataStandard>`:

- `<Kind>` is `Minimal` or `Populated`, the two values `-RestoreTemplate` accepts.
- `<Engine>` is `PostgreSql` or `MsSql`.
- `<DataStandard>` is the Data Standard version, such as `5.2.0`.

For example, `Contoso.Api.Minimal.Template.PostgreSql.5.2.0`.
Use your own organization's prefix.
Never use `EdFi.Api.`, which identifies the Ed-Fi Alliance's packages.

Copy `eng/DatabaseTemplates/MinimalTemplateSettings.psd1` or `PopulatedTemplateSettings.psd1` to a file of your own.
Replace `EdFi.Api` with your prefix in `Id`, `Title`, `PackageProjectName` and `DatabaseBackupName`, and set `Description`, `Authors`, `ProjectUrl` and `License` to your own values.
Keep the `{DatabaseEngine}`, `{StandardVersion}` and `{ArtifactExtension}` placeholders.

### 2. Create a signing key

From the repository root, in PowerShell 7:

```powershell
$keyDirectory = '<a directory outside the repository>'
./eng/DatabaseTemplates/new-template-dev-trust.ps1 -Purpose CI -ProducerName contoso-templates -OutputDirectory $keyDirectory
```

The script writes the private key to `<producer name>.pem` in that directory and prints your producer entry, without changing anything in the checkout.
Its numbered steps describe the Ed-Fi repository's own GitHub setup; for your key, follow this section instead.
Choose a producer name that is not `edfi-alliance-ci` or `local-dev`, starts with a letter or digit, and uses only letters, digits, dots, dashes and underscores.

Keep the private key in your own secret store, and sign only on machines or CI jobs you control.
The producer entry holds only the public key; you give it to consumers in step 5.

If you build and restore templates only on your own machine, `-Purpose Dev` is simpler: it registers a `local-dev` producer in your local overlay.
See [Building a dev-signed package locally](../eng/docker-compose/README.md#building-a-dev-signed-package-locally).

### 3. Build and sign the package

Follow steps 2 and 3 of [Building a dev-signed package locally](../eng/docker-compose/README.md#building-a-dev-signed-package-locally), after setting `$kind` and `$packageDirectory` as that section's opening lines do, with these changes:

- Load your own data into the source stack before building: with the bootstrap script's `-SeedDataPath` for XML interchange files in place of `-SeedTemplate`, or through the API.
- Pass your settings file to `-ConfigFilePath`.
- Pass your own version to `-PackageVersion` in place of `1.0.999`.
  The examples on this page use `1.0.0`.
- Pass your key to `-AttestationSignerKeyPath` and your producer name to `-AttestationProducer`.

Among its outputs in `eng/DatabaseTemplates`, the build writes these three files:

| File | What it is |
| --- | --- |
| `<PackageId>.<Version>.nupkg` | The template |
| `<PackageId>.<Version>.nupkg.attestation.json` | Its attestation |
| `<PackageId>.Attestation.<Version>.nupkg` | The companion package, for NuGet feeds |

Move those three files out of `eng/DatabaseTemplates` and delete the build's other outputs, as in step 4 of that section, but filter on your own package ID instead of `EdFi.Api.$kind.Template.*`.

The build refuses a source database that holds anything its ApiSchema files do not define, including the Configuration Service's schema, so build from a stack started with `-SeparateConfigDatabase`.
Before you publish, restore the package once yourself.
Add your producer entry to your own `template-trust-policy.local.json` and set `DATABASE_TEMPLATE_PACKAGE` to your package ID, both as [step 5](#5-tell-consumers-how-to-trust-and-restore-your-templates) shows for consumers.
Then restore from a package directory, as in step 5 of that README section.
That restore runs the same checks every consumer's restore runs.

To sign a package that was built without a key, run this from `eng/DatabaseTemplates`, with the same version, Data Standard and engine the package was built with:

```powershell
Import-Module ./Template-Management.psm1 -Force
$config = Get-TemplatePackageConfig -ConfigFilePath '<your settings file>' -StandardVersion 5.2.0 -DatabaseEngine postgresql
$attestation = Write-TemplatePackageAttestation -Config $config -PackageVersion 1.0.0 -BackupDirectory '<folder holding the .nupkg>' `
    -AttestationSignerKeyPath "$keyDirectory/contoso-templates.pem" -AttestationProducer contoso-templates
Build-TemplateAttestationCompanionPackage -Config $config -PackageVersion 1.0.0 -BackupDirectory '<folder holding the .nupkg>' -AttestationPath $attestation
```

Both commands write into that folder, and the companion build also leaves a `.attestation-package` work folder there; delete it before you publish the folder.
Any change to a package after it is signed makes restore refuse it.

### 4. Publish

The package and its attestation are not secret.
A signature shows who made the package; it does not decide who can read it.
Publish a template with real student or staff data only to storage that only authorized people can read.

| Where consumers get the template | What to publish | What consumers set |
| --- | --- | --- |
| A shared folder | The `.nupkg` and its `.nupkg.attestation.json`, side by side | `DATABASE_TEMPLATE_FEED_URL` to the folder |
| A NuGet v3 feed anyone can read, on the internet or an internal network | The companion package, then the template | `DATABASE_TEMPLATE_FEED_URL` to the feed's service index URL |
| A NuGet feed that requires credentials | The companion package, then the template | `-PackageDirectory`, after downloading both; see [step 5](#5-tell-consumers-how-to-trust-and-restore-your-templates) |
| Direct delivery | The `.nupkg` and its `.nupkg.attestation.json` | `-PackageDirectory` |

Push the companion before the template, as the Ed-Fi CI does, so the template is never on the feed without its attestation.
Run these from the folder you moved the packages to in step 3:

```shell
dotnet nuget push Contoso.Api.Minimal.Template.PostgreSql.5.2.0.Attestation.1.0.0.nupkg --source '<feed URL>' --api-key '<key>'
dotnet nuget push Contoso.Api.Minimal.Template.PostgreSql.5.2.0.1.0.0.nupkg --source '<feed URL>' --api-key '<key>'
```

Never publish a version twice with different bytes.
Rebuild under a new version instead.
Populated templates can be large, so check the feed's package size limit.

### 5. Tell consumers how to trust and restore your templates

Give consumers your producer entry through a channel separate from the packages, such as your documentation site or source repository.
If the packages and the key come from the same place, whoever can replace one can replace both.

Bootstrap consumers add the entry to the `producers` array of `eng/docker-compose/template-trust-policy.local.json`, creating the file if needed:

```json
{
  "version": 1,
  "producers": [
    {
      "name": "contoso-templates",
      "provider": "detached-attestation",
      "publicKeys": [
        {
          "keyId": "<64 lowercase hex characters>",
          "algorithm": "ECDSA_P256_SHA256",
          "publicKeySpkiB64": "<base64>"
        }
      ]
    }
  ]
}
```

Then they restore from `eng/docker-compose`.
`bootstrap-local-dms.ps1` replaces the env file's `DATABASE_TEMPLATE_PACKAGE` with its Data Standard overlay's value, so set the package ID in the process environment:

```powershell
$env:DATABASE_TEMPLATE_PACKAGE = 'Contoso.Api.Minimal.Template.PostgreSql.5.2.0'
$env:DATABASE_TEMPLATE_NUGET_VERSION = '1.0.0'
$env:DATABASE_TEMPLATE_FEED_URL = '<the folder or feed URL>'
./bootstrap-local-dms.ps1 -RestoreTemplate Minimal
```

Restore swaps the kind and engine segments of the ID to match `-RestoreTemplate` and `-DatabaseEngine`.
Restore on the Data Standard, extensions and database engine the template was built with: restore checks the package against a freshly prepared workspace and refuses a mismatch.

To restore from a feed that requires credentials, download `<PackageId>.<Version>.nupkg` and `<PackageId>.Attestation.<Version>.nupkg` into an empty folder with any client the feed supports.
Then take the attestation out of the companion package and restore from that folder:

```powershell
$env:DATABASE_TEMPLATE_PACKAGE = 'Contoso.Api.Minimal.Template.PostgreSql.5.2.0'
$packageDirectory = '<the folder holding both downloads>'
$downloads = Get-ChildItem -LiteralPath $packageDirectory -File
$companion = $downloads | Where-Object Name -like '*.attestation.*.nupkg' | Select-Object -First 1
$template = $downloads | Where-Object { $_.Name -like '*.nupkg' -and $_.Name -notlike '*.attestation.*.nupkg' } | Select-Object -First 1
$zip = [System.IO.Compression.ZipFile]::OpenRead($companion.FullName)
try {
    $entry = $zip.Entries | Where-Object { $_.Name -like '*.nupkg.attestation.json' } | Select-Object -First 1
    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $packageDirectory "$($template.Name).attestation.json"))
}
finally {
    $zip.Dispose()
}
./bootstrap-local-dms.ps1 -RestoreTemplate Minimal -PackageDirectory $packageDirectory
```

The attestation is saved under the downloaded template's own file name, because restore looks for exactly `<template file name>.attestation.json`.
Restore ignores the companion package left in the folder.
With `-PackageDirectory`, restore does not use `DATABASE_TEMPLATE_FEED_URL`, and `DATABASE_TEMPLATE_NUGET_VERSION` is optional; when it is set, it must match the package's version.

Configuration Service consumers add the entry to the file `TrustPolicyPath` names, set package IDs and versions under `DmsDataStoreProvisioning:Templates`, which must define both the `Minimal` and `Sample` entries, and place each package and its attestation in `ArtifactDirectory`; see [Template package trust](OPERATIONS.md#template-package-trust).

### Rotating your key

Rotate the same way as the [Ed-Fi CI key](#rotating-the-key).
Add the new public key to your producer's `publicKeys`, keep the old one so templates it signed still restore, and ask consumers to update their trust policy.
If the private key may have been exposed, also remove the old key, and tell consumers which template versions it signed.

## Ed-Fi CI signing

Until setup step 5, the Ed-Fi CI publishes PostgreSQL templates unsigned, and until step 6 it holds SQL Server templates back.
A restore from the Ed-Fi feed refuses every template published before signing was turned on.

### How CI signs templates

- The build job packs the template with no signing key and no publishing token.
- The `sign-template-package` job runs in the `template-attestation-signing` environment.
  It downloads the packed template outside the checkout, checks that its SHA-256 matches what the build job recorded, and signs those exact bytes as the `edfi-alliance-ci` producer with `TEMPLATE_ATTESTATION_SIGNING_KEY`.
  It checks the hash again after signing, and removes the key file whether signing succeeds or fails.
- The `build-attestation-companion` job packs the signed attestation into the companion package, `<PackageId>.Attestation`, at the template's version.
  It runs on its own runner, which never receives the key.
- The publish job pushes the companion first and the template second, so a signed template never reaches the feed without its companion.
  A failed or cancelled signing job publishes nothing for that run.
- At a stable release, promotion moves the companion to the release view before the template.

The signing job runs only when all of these hold:

- the run is not a pull request;
- the calling workflow asks for signing: the four template package workflows do, except their SQL Server runs during the [SQL Server hold](#sql-server-templates), and the scheduled smoke test never does;
- the ref is `main` or a `v*` tag;
- the repository variable `TEMPLATE_ATTESTATION_SIGNING_ENABLED` is `true`.

The variable is a configuration switch, not a trust boundary.
While it is unset, template runs skip the signing job and log an "Unattested template build" notice.
Once it is `true`, an eligible run that cannot sign fails instead of publishing an unsigned template.

The boundary is the environment.
A pull request or manual run uses the workflow files from its own branch, so the `if:` conditions in the workflows cannot keep a secret from someone who can push a branch.
The environment releases its secret only to jobs that run on `main` or a `v*` tag.
[CI Publishing Credentials](CI-PUBLISHING-CREDENTIALS.md#why-moving-env-alone-does-not-fix-this) explains this in more detail for the publishing tokens.

The environment has no required reviewers, so merges and releases sign without waiting for an approval.
What stands in for one depends on the ref:

- On `main`, code arrives only through an approved pull request with code-owner review and an approval after the last push.
  `.github/CODEOWNERS` sends changes to the workflows, the signing modules and the trust policy to the automation owners.
- On a `v*` tag, the controls are which tags exist and who can create them; see [setup step 2](#2-restrict-release-tags).
  A tag can point at any commit, and the template workflows run that commit's workflow files with the key: on the push of a tag shaped like `v*.*.*`, such as `v8.2.0`, and on a manual run, which anyone with write access can start on any `v*` tag.
  So every `v*` tag must point at a commit on `main`, and release maintainers, who alone can create one, hold signing authority: they cut a release only from a commit on `main`.
  The tags `v8.1.0` and `v8.1.0-beta2` hold older workflow files that predate the SQL Server hold and read the key under the name `TEMPLATE_ATTESTATION_PRIVATE_KEY`.
  The current workflows read `TEMPLATE_ATTESTATION_SIGNING_KEY` instead, so once signing is on, a manual run on either tag finds no key and fails before it signs or publishes a package.

Publishing is separate from signing.
The publish job runs in the `publishing` environment and follows that environment's rules, which [CI Publishing Credentials](CI-PUBLISHING-CREDENTIALS.md#1-protect-the-publishing-and-release-automation-environments) sets up.

### The settings

| Name | Kind | Where it lives | Purpose |
| --- | --- | --- | --- |
| `template-attestation-signing` | environment | repository | Limits the signing key to jobs on `main` and `v*` tags |
| `TEMPLATE_ATTESTATION_SIGNING_KEY` | secret | `template-attestation-signing` environment only | The `edfi-alliance-ci` private key, in PEM form |
| `TEMPLATE_ATTESTATION_SIGNING_ENABLED` | variable | repository | Turns the signing job on for eligible runs |
| `edfi-alliance-ci` | producer entry | `eng/docker-compose/template-trust-policy.json` | The public key that restore trusts |
| `MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED` | variable | repository | Ends the SQL Server template publication hold; see [SQL Server templates](#sql-server-templates) |

Never store the private key as a repository or organization secret.
Pull request jobs can read those.
Never create a secret named `TEMPLATE_ATTESTATION_PRIVATE_KEY` either, in the environment, the repository or the organization: it is the name the `v8.1.0` and `v8.1.0-beta2` workflows read.

### Setup

A repository administrator does steps 1, 2, 3, 5 and 6.
Step 4 is a pull request.
Do them in this order:

- The environment must be protected before the key goes in.
- The signing variable goes after steps 1 to 4.
  A job that names an environment that does not exist makes GitHub create it with no protection rules.
  Once the variable is `true`, every eligible run without the key fails.
- Step 6 can go together with step 5 or any time after it, once its own conditions hold.

#### 1. Create and protect the `template-attestation-signing` environment

In **Settings → Environments**, create the `template-attestation-signing` environment.

1. **Deployment branches and tags: Selected branches and tags.**
   Add a branch rule for `main` and a tag rule for `v*`.
2. Turn off **Allow administrators to bypass configured protection rules**.

Leave **Required reviewers** off, so that merges and releases sign without a manual step.
[How CI signs templates](#how-ci-signs-templates) describes the review that happens instead.

That review depends on `main` requiring an approved pull request with code-owner review and an approval after the last push.
Confirm it before you continue.
For each ruleset with a pull request rule on `main`, this prints the number of required approvals, which must be at least `1`, then `true` and `true`:

```shell
gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/rules/branches/main --paginate --jq '.[] | select(.type == "pull_request") | .parameters | .required_approving_review_count, .require_code_owner_review, .require_last_push_approval'
```

If it prints nothing, no ruleset requires pull requests on `main`; stop, because the signing model depends on that rule.
These checks read rulesets only, and classic branch protection does not show in them.

It also depends on who can bypass that rule.
This prints each ruleset that holds it, with its bypass list:

```shell
gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/rules/branches/main --paginate --jq '.[] | select(.type == "pull_request") | .ruleset_id' | sort -u | while read -r id; do
  gh api "repos/Ed-Fi-Alliance-OSS/Data-Management-Service/rulesets/$id" --jq '{name, bypass_actors}'
done
```

Each bypass list must be empty or name only release maintainers and administrators, who can get a commit signed by other means anyway.
Anyone else on it could push unreviewed code to `main` and have it signed.
GitHub shows bypass lists only to administrators; anyone else sees `null`.

Add no secret yet.

#### 2. Restrict release tags

The environment accepts runs on `v*` tags, and anyone who can push to the repository can create a tag.
A deployment-ref rule checks the tag's name, not whether its commit was reviewed.
A tag ruleset limits who can create a `v*` tag, though not which commit the tag points at.
Anyone with write access can also run the template workflows manually on a tag that already exists.

First, in **Settings → Rules → Rulesets**, create a tag ruleset:

1. **Name** `Release tag signing`, **Enforcement status** Active.
2. **Target tags:** include the pattern `v*`.
3. **Rules:** turn on **Restrict creations**, **Restrict updates** and **Restrict deletions**.
4. **Bypass list:** the release maintainers only.
   Add no automation identity, such as the owner of `EDFI_BUILD_AGENT_PAT`, because whoever can create a `v*` tag can get its commit signed.

Release maintainers create `v*` tags by hand, and no workflow creates, moves or deletes them.
A release maintainer publishes a GitHub release whose target is a commit on `main`, which creates the tag, so whoever cuts releases must be on the bypass list.

[CI Publishing Credentials step 4](CI-PUBLISHING-CREDENTIALS.md#4-restrict-release-tags) defines two more tag rulesets for the publishing tokens, `Release tags` and `Stable release tags`.
Its `Release tags` also targets `v*`, with the `EDFI_BUILD_AGENT_PAT` identity on its bypass list so that identity can create prerelease tags.
GitHub enforces every active ruleset that targets a tag, and a bypass applies only to its own ruleset, so with `Release tag signing` in place only release maintainers can create `v*` tags.
Keep the prerelease patterns `dms-pre-*` and `cs-pre-*` out of `Release tag signing`: the merge-or-tag workflows create those tags, and `On Release` deletes superseded ones with `GITHUB_TOKEN`.

Then check that every existing `v*` tag points at a commit on `main`.
With the ruleset in place, only release maintainers can add a tag while you check.
From a checkout of the repository, this prints each tag that does not:

```shell
git fetch origin main
git ls-remote --tags --refs origin 'v*' | while read -r sha ref; do
  if ! git fetch -q origin "$ref"; then echo "Could not fetch: ${ref#refs/tags/}"
  elif ! git merge-base --is-ancestor "$sha^{commit}" origin/main; then echo "Not on main: ${ref#refs/tags/}"
  fi
done
```

A release maintainer deletes each tag it prints as not on `main`, with `gh release delete <tag> --cleanup-tag` when a GitHub release uses the tag, or `git push origin --delete <tag>` otherwise.
Run the check again for any tag it could not fetch.
The ruleset lets only release maintainers delete a `v*` tag.

#### 3. Generate the key and install it

Do this in one sitting, on a trusted machine, from an up-to-date checkout of `main`, in PowerShell 7:

```powershell
$keyDirectory = New-Item -ItemType Directory -Path (Join-Path ([System.IO.Path]::GetTempPath()) "template-signing-$([guid]::NewGuid().ToString('N'))")
./eng/DatabaseTemplates/new-template-dev-trust.ps1 -Purpose CI -OutputDirectory $keyDirectory
Get-Content -Raw (Join-Path $keyDirectory 'edfi-alliance-ci.pem') |
    gh secret set TEMPLATE_ATTESTATION_SIGNING_KEY --env template-attestation-signing -R Ed-Fi-Alliance-OSS/Data-Management-Service
if ($LASTEXITCODE -eq 0) { Remove-Item -LiteralPath $keyDirectory -Recurse -Force } else { Write-Error "Installing the secret failed; the key is still in $keyDirectory." }
```

The script generates an ECDSA P-256 keypair and prints a producer entry like this:

```json
{
  "name": "edfi-alliance-ci",
  "provider": "detached-attestation",
  "publicKeys": [
    {
      "keyId": "<64 lowercase hex characters>",
      "algorithm": "ECDSA_P256_SHA256",
      "publicKeySpkiB64": "<base64>"
    }
  ]
}
```

Copy that entry for step 4.
It holds only the public key, so it is safe to paste into a pull request.

Installing the secret through **Settings → Environments → template-attestation-signing → Add environment secret** works too.
Either way, never paste the private key into an issue, a chat, a log or this repository.

Outside a rotation, keep no copy of the private key.
If it is lost, generate a new one as described in [Rotating the key](#rotating-the-key).

#### 4. Trust the CI producer

A pull request adds the printed entry to the `producers` array of `eng/docker-compose/template-trust-policy.json`.
The same pull request updates the pages that say the tracked policy lists no producers:

- "Restoring the datastore from a database template (bootstrap restore)" in `eng/docker-compose/README.md`;
- "Restore the Datastore from a Database Template Package" in `GETTING_STARTED.md`;
- "Template package trust" in `docs/OPERATIONS.md`.

It also changes the `ships fail-closed` test in `eng/DatabaseTemplates/tests/Template-DevTrust.Tests.ps1`, which expects the tracked policy to list no producers.

Restore checks that each `keyId` is the SHA-256 of its own `publicKeySpkiB64`, so a damaged paste fails loudly instead of trusting a different key.

#### 5. Turn signing on

```shell
gh variable set TEMPLATE_ATTESTATION_SIGNING_ENABLED --body true -R Ed-Fi-Alliance-OSS/Data-Management-Service
```

Every push to `main` runs the template workflows, so the next merge signs its templates.
[Releases](#releases) describes what happens at a release.

#### 6. End the SQL Server hold

Two conditions from [SQL Server native DocumentCache rollout](RELATIONAL-BACKEND.md#sql-server-native-documentcache-rollout) must hold first:

- The four SQL Server packages passed its qualification gate.
  [Verification](#verification) records the run that passed it.
- A release maintainer has recorded the CDC release decision it asks for.
  Managed CDC enablement rejects native SQL Server databases, which these templates restore, until DMS ships a CDC worker qualified for native `DocumentJson`.

Then:

```shell
gh variable set MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED --body true -R Ed-Fi-Alliance-OSS/Data-Management-Service
```

From the next merge to `main`, SQL Server template runs publish signed templates too.

### SQL Server templates

SQL Server template publication has its own first-publication hold, which began with the move to native `json` storage.
Pushes publish SQL Server templates only when both `MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED` and `TEMPLATE_ATTESTATION_SIGNING_ENABLED` are `true`.
Setup step 5 alone publishes PostgreSQL templates only, and [step 6](#6-end-the-sql-server-hold) adds SQL Server.
While the hold is on, SQL Server template runs build and verify their packages without signing them.
Manual runs on the older `v8.1.0` and `v8.1.0-beta2` tags cannot sign either; see [How CI signs templates](#how-ci-signs-templates).

Until step 6:

- SQL Server templates are not published.
- Release promotion refuses a SQL Server template that has no companion.
- Release readiness reports the SQL Server templates and their companions as missing, and notes the hold.

### Releases

- Every merge to `main` signs and publishes a prerelease version of each PostgreSQL template, and of each SQL Server template once [step 6](#6-end-the-sql-server-hold) is done.
  Runs on `main` do not cancel each other, so each merge publishes its own version.
- A release maintainer publishes the GitHub release for a new tag such as `v8.2.0` as a pre-release, targeting a commit on `main`.
  That pushes the tag, and because the template workflows start on pushes of `v*.*.*` tags, the tag's template runs sign and publish the release version.
  Tag only a commit whose workflows read `TEMPLATE_ATTESTATION_SIGNING_KEY`: an older commit's runs cannot sign.
- Releases cut from a `patch-*` branch are not covered yet.
  Their tags would not point at commits on `main`, which [setup step 2](#2-restrict-release-tags) requires, and a branch cut from `v8.1.0` reads the key under its old name.
  Decide how such a release is signed before cutting one.
- Flipping the release to a full release promotes each template's companion, then the template, to the release view.
  Promotion signs nothing, so let the tag runs finish first.
  For a version with no companion, PostgreSQL promotion moves the template alone, and SQL Server promotion fails.
  Release readiness reports any template that is missing at the release version, and any missing SQL Server companion.
- The release notes say from which version published templates can be restored with `-RestoreTemplate`, for PostgreSQL and, once step 6 is done, for SQL Server.
- None of this waits for an approval to sign.
  Publishing follows the `publishing` environment's rules; see [How CI signs templates](#how-ci-signs-templates).

### Rotating the key

Rotation is manual by design.
The script never overwrites an existing key file or producer entry.

1. Run `new-template-dev-trust.ps1 -Purpose CI` into a new, empty directory outside the repository, as the first two lines of the step 3 snippet do.
   Keep the key file until step 3 below.
2. In a pull request, copy the new element of the printed `publicKeys` array into the `publicKeys` array of the existing `edfi-alliance-ci` producer.
   Do not add a second producer with the same name, because restore rejects it.
   Keep the old key in the array, so templates it already signed still restore.
3. Right after that pull request merges, set `$keyDirectory` to the directory from step 1 again if you are in a new session.
   Then install the new private key with the last three lines of the step 3 snippet, which also check the result and delete the key file.

If the private key may have been exposed, rotate it, and also remove the old key from `publicKeys` in the same pull request.
Runs that sign between that merge and the secret replacement use the removed key, and their versions cannot be restored, so replace the secret right after the merge and cut no release in between.
Templates signed with the removed key then stop restoring from any checkout that includes the removal.
Checkouts from before it still trust the old key, so state which template versions are affected.

Configuration Service deployments read their own copy of the trust policy through `DmsDataStoreProvisioning:TrustPolicyPath`.
Each deployment that trusts `edfi-alliance-ci` has to update its copy after a rotation; see [Template package trust](OPERATIONS.md#template-package-trust).

### Read-only inspection

These commands only read settings, and none of them print a secret value:

```shell
# The environment, its protection rules and its deployment-ref rules
gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/environments/template-attestation-signing
gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/environments/template-attestation-signing/deployment-branch-policies

# The secret name in the environment, and that neither secret name exists in the repository or the organization
gh secret list --env template-attestation-signing -R Ed-Fi-Alliance-OSS/Data-Management-Service
gh secret list -R Ed-Fi-Alliance-OSS/Data-Management-Service
gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/organization-secrets --paginate --jq '.secrets[].name'

# The Release tag signing ruleset with its rules and bypass list (the bypass list shows only to administrators)
gh api "repos/Ed-Fi-Alliance-OSS/Data-Management-Service/rulesets/$(gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/rulesets --paginate --jq '.[] | select(.name == "Release tag signing") | .id')"

# The pull request rule on main (expect require_code_owner_review and require_last_push_approval: true)
gh api repos/Ed-Fi-Alliance-OSS/Data-Management-Service/rules/branches/main --paginate --jq '.[] | select(.type == "pull_request") | .parameters'

# Who can bypass that rule: run the second check in setup step 1

# Every v* tag points at a commit on main: run the check in setup step 2, which prints nothing when all do

# Variables
gh variable list -R Ed-Fi-Alliance-OSS/Data-Management-Service
```

### Verification

| Check | Status |
| --- | --- |
| 1. Settings are in place | Not run. Needs setup steps 1 to 5, and 6 for SQL Server |
| 2. Main runs publish signed templates | Not run. Needs setup steps 1 to 5, and 6 for SQL Server |
| 3. Feed restore accepts a signed template | Not run. Needs check 2 |
| 4. Unsigned and untrusted templates are still refused | Baseline recorded (see below). The trust check needs check 2 |
| 5. The release promotes each companion with its template | Not run. Needs the next stable release |
| 6. SQL Server packages pass the qualification gate | Passed on 2026-12-08 (see below) |

1. **Settings are in place.**
   The [inspection](#read-only-inspection) shows the environment with deployment refs limited to `main` and `v*`, no required reviewers, and administrator bypass off.
   The environment lists `TEMPLATE_ATTESTATION_SIGNING_KEY`, neither the repository nor the organization does, and none of the three holds a secret named `TEMPLATE_ATTESTATION_PRIVATE_KEY`.
   The `Release tag signing` ruleset is active with only release maintainers on its bypass list, and every `v*` tag points at a commit on `main`.
   `main` requires an approved pull request with code-owner review and an approval after the last push, and only release maintainers and administrators can bypass that rule.
   `TEMPLATE_ATTESTATION_SIGNING_ENABLED` is `true`.
   After step 6, `MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED` is `true` as well.
2. **Main runs publish signed templates.**
   After the next merge to `main`, the `Sign` and `Build ... Attestation Companion` jobs of each template run succeed for both Data Standards: PostgreSQL after step 5, and SQL Server after step 6.
   The feed then holds `<PackageId>.Attestation` at the template's version.
   For example, this lists the companion versions of the Minimal PostgreSQL 5.2.0 template:

   ```shell
   curl -s https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/flat2/edfi.api.minimal.template.postgresql.5.2.0.attestation/index.json
   ```

3. **Feed restore accepts a signed template.**
   On a checkout that includes the producer entry, run from `eng/docker-compose`, with `DATABASE_TEMPLATE_NUGET_VERSION` set to a signed version:

   ```powershell
   ./bootstrap-local-dms.ps1 -RestoreTemplate Minimal
   ./bootstrap-local-dms.ps1 -d
   ./bootstrap-local-dms.ps1 -RestoreTemplate Populated
   ./bootstrap-local-dms.ps1 -d
   ```

   Restore refuses to start while the stack is running, so each restore is followed by `-d`.
   After step 6, repeat with `-DatabaseEngine mssql` on every command.
   For SQL Server, the rollout guide also asks for the run URLs and digests of the four published packages, and for a Configuration Service restore with `edfi-alliance-ci` in its trust policy.
4. **Unsigned and untrusted templates are still refused.**
   A template version published before signing was turned on is refused because it has no companion.
   A signed version restored from a checkout without the producer entry is refused because no trusted producer matches its key.
5. **The release promotes each companion with its template.**
   At the next stable release, each template's companion reaches the release view with it.
   The release notes say from which version published templates can be restored with `-RestoreTemplate`.
6. **SQL Server packages pass the qualification gate.**
   The four SQL Server packages pass the restore-consumer gate in [SQL Server native DocumentCache rollout](RELATIONAL-BACKEND.md#sql-server-native-documentcache-rollout).
   If SQL Server template or provisioning code changes before step 6, qualify the new packages again.

Recorded on 2026-12-07 at commit `dbaf5b536`, before any setup: `-RestoreTemplate Minimal` and `-RestoreTemplate Populated` were refused for PostgreSQL `8.1.1-alpha.0.46` and SQL Server `8.1.1-alpha.0.28`, the newest versions on the feed.
Each was refused before any Docker activity, with "The companion attestation package '<PackageId>.Attestation' version '<version>' could not be resolved from the feed", a 404.
Those versions stay unsigned, so they serve as the check 4 control once signing is on.

The SQL Server gate passed on 2026-12-08 for the packages that `main` built at commit `e7a126599`, version `8.1.1-alpha.0.47`.
They came from runs [47978732121](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/47978732121) (Minimal) and [47978732100](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/actions/runs/47978732100) (Populated).
During the hold, a push to `main` builds and verifies the packages without publishing them, as the build-only dispatch in the rollout guide does.

| Package | SHA-256 | Documents | Descriptors | Schools |
| --- | --- | --- | --- | --- |
| Minimal 5.2.0 | `401e978c448ede9015a7abe24109098804356d0d55f5e73fed0ee5f81e142fa5` | 3,350 | 3,303 | 0 |
| Minimal 6.1.0 | `0d0489e43fee8659ea5c311d7392d4ec013fd1bc670109dbc4287f70ac405660` | 4,035 | 3,988 | 0 |
| Populated 5.2.0 | `e40846f9c5e04b6fedc1d5fc6ae6426b330314d5070460f746f44fb8db66fc24` | 104,798 | 3,327 | 3 |
| Populated 6.1.0 | `d400c9e95092c0b9fb236674fc0701e1adbbbf740215bc4aacc76a5d0a237063` | 104,554 | 4,012 | 3 |

- Each digest matches its run's `verification.json`.
  Each restore manifest reports format 2, `documentJsonColumnType` `json` and `mssqlPhysicalSchemaVersion` `v2`.
- The runs' own verification passed: catalog checks on the source and restored databases, the counts above, and descriptors and schools served through the API.
- Each package restored through `bootstrap-local-dms.ps1 -DatabaseEngine mssql -RestoreTemplate <kind> -PackageDirectory <folder>` with the matching `-DataStandardVersion`, using a development attestation over the unchanged package.
  Each restored database held the counts above, a `json` `DocumentJson` column and the `v2` marker, and DMS started on it.
- The Configuration Service's `MssqlRealPackageTests` passed 29 of 29, with nothing skipped, for each Data Standard's Minimal and Populated pair.
- Both consumers ran against SQL Server 17.0.5065.9, the same image the runs built with.

As of 2026-12-08, the CDC release decision that step 6 also needs was not recorded.
