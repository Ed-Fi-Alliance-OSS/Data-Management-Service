# Ed-Fi API 8.1.1 release notes: destinations, approvers and order

**Draft for confirmation (step 3.6).** This record lists where the 8.1.1 release notes are published, who
approves each destination, and in which order they go out. It publishes nothing and changes no
repository setting. Facts were read on 2026-12-15. Repository rules come from the GitHub rules API, and
Jira and Confluence fields are quoted with the date they were read. An owner or date that no one has
confirmed in writing is marked **Pending**.

The order follows [Releasing the Ed-Fi API](../../RELEASING.md) and the
[qualification order](upgrade/qualification-order.md).

## Destinations

| # | Destination | What it carries | How it is published | Rules that apply |
| --- | --- | --- | --- | --- |
| P1 | `docs/changelog/8.1.1.md` in this repository, with `docs/DATA-STRICTNESS.md` and `docs/UPGRADE-8.1.1.md` | The release-notes text (steps 1.8, 1.9, 3.2, 3.4, 5.6). Its upgrade entry has stable links only: the runbook and the GitHub Release `v8.1.1` (2.6a) | Pull request to `main` | One approving review. Code-owner review is on, but `.github/CODEOWNERS` covers only `.github/**`, so these files need one approval from anyone with write access. The merge queue merges by squash |
| P2 | GitHub Release `v8.1.1` body | "What's New in 8.1.1", "Upgrading from 8.1.0", links to the changelog and runbook at the tag, and image names (4.2). After qualification: the archive name, its SHA-256 and a link to the qualification record (2.6b) | `gh release create vX.Y.Z --target <sha> --prerelease --notes-file RELEASE_NOTES.md`, then `gh release edit` to add the 2.6b items ([RELEASING.md, Publish the pre-release](../../RELEASING.md#2-publish-the-pre-release)) | Only the release maintainers can create or delete a `v*` tag ([CI Publishing Credentials, Restrict release tags](../../docs/CI-PUBLISHING-CREDENTIALS.md#4-restrict-release-tags)). The promotion jobs of On Release wait for a `publishing` environment reviewer when the environment requires one |
| P3 | docs.ed-fi.org, from [`Ed-Fi-Alliance-OSS/ed-fi-alliance-oss.github.io`](https://github.com/Ed-Fi-Alliance-OSS/ed-fi-alliance-oss.github.io): `odsApi_versioned_docs/version-8/whats-new/release-notes.md`, `whats-new-in-this-release.md` and `whats-new-in-prev-v8x-releases.md` | A new "Ed-Fi API v8.1.1 - Release Notes" section, "Case-Sensitive Property Names" scoped to 8.0 and 8.1.0, the PostgreSQL coverage from 3.2, and the AC 4 guidance from 5.6 (4.3) | Pull request to that repository's `main`. Merging deploys the site: `.github/workflows/on-merge-main.yml` builds Docusaurus and deploys to GitHub Pages | One approving review, approval of the last push, the `license/cla` check, the two BIDI scan checks, and a squash merge queue. Code-owner review is on, but that repository's `CODEOWNERS` covers only `.github/**` (`@ed-fi-alliance-oss/ed-fi-tech`) |
| P4 | The 2.5 qualification record, in `docs/UPGRADE-8.1.1-PILOT.md` in this repository | The final-package qualification ("Final release qualification" section) | Pull request to `main` after the tag, because qualification runs on the published archive (2.5). P2, and P3 if chosen, link to it at the commit that adds it | As P1 |
| P5 | Follow-up: the published DMS-1738 performance report (step 3.5) | The figures and the link to the report | If the report is published after the tag: a pull request to `main` for the changelog (not in the tagged changelog), a P3 follow-up pull request, and a P2 edit that links the report | As P1, P2 and P3 |

DMS-1766 owns the public upgrade guide in the docs site (DMS-1766 AC 6). P3 links to it, and it links
to P3 (decision D3).

## Order

1. **The reviewed text lands on `main` (P1).** This includes the changelog with stable upgrade links
   (2.6a), the runbook with its alternate paths (2.7), frozen on `main` (2.4 item 2), and the AC 4
   draft (5.6) on evidence labelled provisional. The changelog link in the release body points at the
   tag, so this commit must be the tagged commit or one of its ancestors. Pushing needs approval at the
   pre-push checkpoint (4.5a).
2. **A release maintainer publishes the pre-release (P2).** The target is a commit on `main` that
   contains step 1. The body is the 4.2 draft, with the package identity marked pending. This creates
   the tag `v8.1.1` and starts the builders.
3. **Post-tag verification (4.5b).** DMS-1766 builds and publishes the package against the tagged
   builds. Then come the final 1.4–1.7, 2.5 on the exact published archive, and the final AC 4 checks
   (5.3–5.5).
4. **Qualification is published (P4, then P2).** The 2.5 record lands on `main`. A release maintainer
   edits the release body to add the archive name, its SHA-256 and the record link (2.6b).
5. **Corrections.** If verification finds the tagged upgrade guidance materially incorrect (2.6b), the
   pre-release is deleted with its tag (`gh release delete vX.Y.Z --cleanup-tag`), and the order
   restarts at step 1. Any other correction goes in the release body and the docs site.
6. **Promotion.** Verify Release Readiness runs green. The release maintainer then flips the release
   to a full release, and On Release promotes the packages and images
   ([RELEASING.md, Check readiness](../../RELEASING.md#3-check-readiness)). This checkpoint does not
   report the release ready for promotion until 2.5 passes (4.5b).
7. **The docs site (P3).** The pull request is opened for review before the tag and merged after the
   flip, so the site does not describe an unreleased version. The merge publishes the site.
   Precedent: the v8.1 documentation pull request (#692) was opened on 2026-10-20 and merged on
   2026-11-06. The `v8.1.0` GitHub Release was published on 2026-11-05. The merge timing is a
   recommendation and is **Pending** confirmation.
8. **Follow-ups (P5).** The DMS-1738 report, if it is published after the tag.

## Owners and approvers

| Role | Responsible for | Who | Status |
| --- | --- | --- | --- |
| DMS-1739 assignee | The release-notes text and evidence; the 4.2 release-body draft; the 4.3 docs-site branch | DMS-1739 assignee in Jira (read 2026-12-15) | Confirmed |
| P1 and P4 reviewer | One approving review on this repository's pull requests | A reviewer with write access | **Pending:** not named |
| Release maintainer | Creating the tag, publishing and editing the release body (P2), recutting, flipping | A member of the release-tag ruleset bypass list | **Pending:** not named |
| `publishing` environment reviewer | Approving the On Release promotion jobs | The environment's required reviewers | **Pending:** not named |
| Release lead | Confirming the order (D1), the release date, and any decision to promote while AC 2 or AC 4 is open | Not named | **Pending** |
| Product owner | D3 (docs-site ownership), D5 (no spike figures), the release date | Not named | **Pending** |
| DMS-1766 owner | The final package, the joint qualification (D6), and the public upgrade guide | [DMS-1766](https://edfi.atlassian.net/browse/DMS-1766) was Open and unassigned on 2026-12-15 | **Pending** |
| DMS-1738 owner | Publishing the v8.1.1 performance report | [DMS-1738](https://edfi.atlassian.net/browse/DMS-1738) is Open and unassigned (read 2026-12-15) | **Pending** |
| P3 reviewer | One approving review on the docs-site pull request | A reviewer with write access to that repository | **Pending:** not named |

## Dates

The sources disagree, and no date is confirmed in writing. **Pending:** the release date, settled in
writing by the release lead and the product owner.

| Source | Date | Read |
| --- | --- | --- |
| Jira fix version "Ed-Fi API v8.1.1" | Release date 2027-01-15, not released | 2026-12-15 |
| Confluence "Ed-Fi API v8.1.1 Backlog" (page 2990309382, last updated 2026-12-04, marked "Proposed, not committed") | Fix-version release date Jan 29, 2027; code complete Jan 8 | 2026-12-15 |
| [DMS-1738](https://edfi.atlassian.net/browse/DMS-1738) description | The report is for "the January 22, 2027 release-candidate review" | 2026-12-15 |

The DMS-1738 review date falls after the Jira release date. If the release goes first, step 3.4's text
ships without figures, and step 3.5 follows as P5.

## Open items

1. **Named approvers and dates.** Every row marked **Pending** above.
2. **Docs-site merge timing.** Recommended after the flip (Order, step 7).
3. **Where the 2.6b items go.** The qualification order allows the release body or the public release
   notes. Recommended: the release body, which the tagged changelog links. The docs site links to the
   GitHub Release.
4. **Branch commits cited in evidence.** Both repositories merge by squash, so commits on this branch
   are not on `main` after the merge. Six lines cite branch commits:
   - `performance/postgresql-tuning-changelog-trace.md:25` and `:46` (`be4914d6d`)
   - `upgrade/qualification-order.md:77` (`f6dcd12bc`)
   - `upgrade/catalog-checks/README.md:109` (`bdf13e7b4`)
   - `client-compatibility/results/candidate-dms-pre-8.1.1-alpha.0.63-additions-pgsql.md:15` and
     `candidate-dms-pre-8.1.1-alpha.0.63-mssql.md:28` (`55202e843`)

   Before the P1 pull request, each needs to cite something that survives the merge. Options are the
   file's SHA-256 (four of the six lines already give a digest beside the commit), or the evidence's state "on branch `DMS-1739`".
   The fix is its own reviewed step.

## Not covered here

- Publishing to any destination, opening any pull request, or editing any release. Each needs its own
  approval (4.5a, 4.5b, 4.3).
- The docs-site checkout (D7), which waits for step 4.3.
- Any Jira change.
