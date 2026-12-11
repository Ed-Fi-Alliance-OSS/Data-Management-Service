# Releasing the Ed-Fi API

This page is the runbook for publishing a stable release `vX.Y.Z` of the Ed-Fi API and the Ed-Fi API Configuration Service.
A release is two stages.
Publishing the GitHub Release `vX.Y.Z` as a pre-release creates the tag and starts the builders.
Flipping it to a full release promotes every package and image, in one On Release run.

Run the commands from any checkout with the `gh` CLI signed in to an account that can publish releases in this repository.
Replace `X.Y.Z` with the release version, for example `8.1.0`.

## What a release is made of

The release manifest in `eng/ci/release-manifest.psm1` is the one list of what a release produces.
It names the packages, the images, the builder workflows and the release assets.
Every check below reads it, so this page does not repeat the list.

Publishing the pre-release starts these builders:

- `on-dms-merge-or-tag.yml` and `on-config-merge-or-tag.yml`, which cut the `dms-pre-X.Y.Z` and `cs-pre-X.Y.Z` pre-releases.
- `on-prerelease.yml`, once for each of those two pre-releases.
  It builds and pushes the application packages, the Security Metadata Tools package, the contracts and the pre-release images.
- The four template workflows and the two SDK workflows, which build and push their packages.

## 1. Prepare

1. Write the release notes in a file, for example `RELEASE_NOTES.md`, outside the repository or uncommitted.
2. Choose the target commit.
   It must be on `main`, and it must already contain `.github/workflows/on-release.yml` and `eng/ci/Test-ReleaseReadiness.ps1` in the form you intend to release with.
   The builders and On Release run the workflow files of the tag's commit, so the release is built and promoted by that commit's rules.
3. Do not freeze `main`.
   The release is built from the tag's commit, so `main` can keep moving while the builders run.

Check that the commit is what you mean to release:

```shell
git fetch origin
git log -1 --format='%H %s' <sha>
```

## 2. Publish the pre-release

Publish the GitHub Release as a pre-release that targets the commit.
This creates the tag `vX.Y.Z` at that commit and starts the builders.

```shell
gh release create vX.Y.Z --target <sha> --prerelease --title "vX.Y.Z" --notes-file RELEASE_NOTES.md
```

The release can be created in the GitHub UI instead: choose the tag `vX.Y.Z`, create it on the target commit, and check **Set as a pre-release**.
The tag rules in [CI Publishing Credentials](./docs/CI-PUBLISHING-CREDENTIALS.md#4-restrict-release-tags) let only the release maintainers create a `v*` tag.

Do not use `--verify-tag`, because the tag does not exist yet.

To abandon the release before the flip, delete it together with its tag:

```shell
gh release delete vX.Y.Z --cleanup-tag
```

Without `--cleanup-tag` the tag stays, and On Release keeps the pre-releases built for a `v` tag, so `dms-pre-X.Y.Z` and `cs-pre-X.Y.Z` would never be cleaned up.
The same tag rules let only the release maintainers delete a `v*` tag.

Read the state of the release and the builders:

```shell
gh release view vX.Y.Z --json tagName,isPrerelease,targetCommitish,url
sha=$(git ls-remote --tags origin refs/tags/vX.Y.Z | cut -f1)
gh run list --commit "$sha" --json workflowName,event,status,conclusion,url
```

The builders take a while to finish.
The readiness check in the next step reports which ones are not done.

## 3. Check readiness

Dispatch Verify Release Readiness for the tag.

```shell
gh workflow run verify-release-readiness.yml -f tag=vX.Y.Z
```

The run reads the readiness script from the tag's own tree and checks, from the release manifest:

- **Release:** the GitHub Release is still a pre-release.
- **Builder:** the latest run of each builder workflow for the tag's commit succeeded.
- **Image:** the pre-release images `dms-pre-X.Y.Z`, `dms-pre-X.Y`, `cs-pre-X.Y.Z` and `cs-pre-X.Y` resolve, and each `X.Y` image has the digest of its `X.Y.Z` image.
- **Asset:** every release asset the manifest lists is attached to the GitHub Release.
- **Feed:** every package, and each attestation companion the manifest requires, is in the feed's Local view at its expected version.

The run writes one line per check to its log and a checklist to its summary.
When every check passes, it posts `:white_check_mark: READY TO PROMOTE vX.Y.Z` with a link to the run in Slack.
Dispatch it from `main`, which is the default, or from the tag, because a run from any other ref stays quiet.

Wait for the run to finish green and for the Slack post before the next step.
If a check fails, the summary names the row and what was expected.
Fix the cause, wait for the builder to finish, and dispatch the check again.

Read the run:

```shell
gh run list --workflow verify-release-readiness.yml --limit 5
gh run view <run-id>
gh run view <run-id> --log-failed
```

## 4. Flip to a full release

Flip the release only after the readiness run is green.

```shell
gh release edit vX.Y.Z --prerelease=false
```

The UI equivalent is to edit the release and clear **Set as a pre-release**.
GitHub sends the `released` event, which starts On Release for the tag.

Flipping before readiness is green fails On Release.
On Release does not wait for the builders, because the readiness check in [Check readiness](#3-check-readiness) is what says they are done.
A package that is not on the feed yet fails its promotion, and a pre-release image that does not exist yet fails its image job.
The recovery is in [When a step fails](#6-when-a-step-fails): wait until the missing builds are done, then use **Re-run failed jobs**.

## 5. Watch On Release

One On Release run does everything:

- **Delete Unnecessary Pre-Releases** deletes the other pre-releases, and any pre-release tag left without its release.
  It keeps the pre-releases built for a `v` tag, so the `dms-pre-X.Y.Z` and `cs-pre-X.Y.Z` releases of this release stay.
- **Promote Azure Artifact** promotes every package of the release manifest into the feed's Release view, in one step named **Promote Release Packages**.
  It continues past a failed package and fails at the end, naming each package it could not promote.
  Its summary lists each package with its version and outcome.
- **Release Tag DMS Image** and **Release Tag Configuration Image** tag the pre-release images as `X.Y.Z` and `X.Y`.
  `X.Y` is written only for the newest full release of its line, that is, a published GitHub Release that is not a pre-release, so a rerun or a dispatch of an older release leaves `X.Y` on the newer one.
  A pre-release, a draft or a tag with no release does not count.
- **Verify Release** runs after those four jobs succeed.
  It checks that the released images carry the digest of the pre-release images they came from, and that every package is in the Release view.
  For an `X.Y` image it follows the same rule: when a newer full release is on the line, the `X.Y` row passes as not checked and names that release.
  A pre-release, a draft or a tag with no release does not count there either.
  On success it posts `:tada: Ed-Fi API vX.Y.Z released` with a link to the run in Slack.

The three jobs that promote or tag run in the `publishing` environment, so they wait for a reviewer when the environment requires one.
See [CI Publishing Credentials](./docs/CI-PUBLISHING-CREDENTIALS.md#1-protect-the-publishing-and-release-automation-environments).

Read the run:

```shell
gh run list --workflow on-release.yml --limit 5
gh run view <run-id>
gh run view <run-id> --json jobs --jq '.jobs[] | [.name, .conclusion] | @tsv'
```

Read the images, with no login.
The `Digest:` line at the top of each output is the digest of the image.
The digest of `X.Y.Z` must equal the digest of `dms-pre-X.Y.Z`, and likewise for `cs-pre-X.Y.Z` and the Configuration Service image `edfialliance/ed-fi-api-configuration-service`.
So must the digest of `X.Y`, unless a newer full release of the line already owns it:

```shell
docker buildx imagetools inspect edfialliance/ed-fi-api:dms-pre-X.Y.Z
docker buildx imagetools inspect edfialliance/ed-fi-api:X.Y.Z
docker buildx imagetools inspect edfialliance/ed-fi-api:X.Y
docker buildx imagetools inspect edfialliance/ed-fi-api-configuration-service:cs-pre-X.Y.Z
docker buildx imagetools inspect edfialliance/ed-fi-api-configuration-service:X.Y.Z
docker buildx imagetools inspect edfialliance/ed-fi-api-configuration-service:X.Y
```

The release is done when the run is green and the Slack post appears.

## 6. When a step fails

Open the failed run, and choose **Re-run failed jobs**.
The command line equivalent is:

```shell
gh run rerun <run-id> --failed
```

This reruns only the failed jobs, and the jobs that depend on them run after.
A job that already succeeded is not run again.
The rerun keeps the original commit and the same workflow files.
Do not use **Re-run all jobs** for On Release before comparing the image digests with the commands in [Watch On Release](#5-watch-on-release), because the image job copies the pre-release tag to the release tags again.
The release tag `X.Y.Z` of each image should already have the digest of its pre-release tag, `dms-pre-X.Y.Z` or `cs-pre-X.Y.Z`.
If a pre-release tag was moved since, a rerun would move the release tags with it.

GitHub allows a rerun only up to 30 days after the run.
After that, start On Release again on the tag:

```shell
gh workflow run on-release.yml --ref vX.Y.Z
```

This runs the workflow file in the tag, so a tag that predates this runbook runs that release's older On Release.
Like **Re-run all jobs**, it runs every job again, so compare the image digests first, as described above.
[What a rerun of On Release does to what already succeeded](#what-a-rerun-of-on-release-does-to-what-already-succeeded) describes what each job does when it runs again.

[When a publishing run fails](./docs/CI-PUBLISHING-CREDENTIALS.md#when-a-publishing-run-fails) covers approvals, and a tag whose commit predates the credential changes.

### What a rerun of On Release does to what already succeeded

- **Packages other than templates.**
  The promotion step checks the feed first.
  A package already in the Release view is left alone, and the step logs that there was nothing to do.
  A package that is in the Local view and not yet in the Release view is promoted.
  A package in neither view fails, so a package that was not pushed yet is reported and not skipped.
- **Templates.**
  The promotion does not check the Release view first.
  Each template is promoted again with its attestation companion, the companion first, even when it was promoted before.
  A SQL Server template whose companion is not on the feed fails.
  A PostgreSQL template whose companion is not on the feed is promoted alone, and the log carries a notice.
- **Pre-release cleanup.**
  The job plans again from what exists now.
  A release or tag that is already gone counts as deleted.
  A deletion that fails for another reason stops the job and names the item, and the next rerun resumes from there.
- **Image tagging.**
  A succeeded image job is not rerun.
  A rerun of a failed one resolves the pre-release tag to its digest and writes the `X.Y.Z` and `X.Y` tags from it again, so a tag an earlier attempt already wrote is rewritten with the same digest.
  Which tags it writes follows the `X.Y` rule in [Watch On Release](#5-watch-on-release).
  If the job failed after writing a tag, the script's error says a release tag may already point at the digest, and asks you to check which digest the pre-release tag and each release tag point at before rerunning.
- **Verify Release.**
  It publishes nothing, so it can be rerun at will.
  It posts to Slack only when it succeeds.

### If the SQL Server templates are still held

The SQL Server templates are published only when the repository variables `MSSQL_TEMPLATE_V2_PUBLICATION_ENABLED` and `TEMPLATE_ATTESTATION_SIGNING_ENABLED` are both `true` on the run that pushes the tag.
When either is not, the publish job of each SQL Server template workflow is skipped on the push of the `v` tag, so neither the SQL Server templates nor their companions reach the feed.
The two variables are read when a workflow runs, so changing them afterwards does not publish anything by itself.

The hold does not exempt a package from the release:

- The readiness check treats a held package like any other.
  Its Feed rows fail, and each failed row names the hold.
  So the check is not green until the held packages are published.
- If the release is flipped anyway, the promotion step fails for each held template, because a SQL Server template cannot be promoted without its published companion.
  The other packages are still promoted, and the step ends by naming the templates that failed.
  Verify Release is skipped, so there is no Slack post.

To recover, set both variables to `true`, then publish the templates from the tag by dispatching each SQL Server template workflow on the tag, and use **Re-run failed jobs** on On Release once they have published:

```shell
gh workflow run EdFi.Api.Minimal.Template.MsSql.yml --ref vX.Y.Z -f publish_package=true
gh workflow run EdFi.Api.Populated.Template.MsSql.yml --ref vX.Y.Z -f publish_package=true
```

Those runs push to the feed, so they wait for the `publishing` approval like any other publication.
Check readiness again before the rerun if you want to see the Feed rows pass.
Its Release row fails at that point, because the release is already a full release.
