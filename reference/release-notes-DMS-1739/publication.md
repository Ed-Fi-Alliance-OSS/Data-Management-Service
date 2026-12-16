# Ed-Fi API 8.1.1 release notes: destinations, approvers and order

**Step 3.6.** The destinations were approved at the step 3.6 review on 2026-12-15. Owners and dates not
confirmed in writing stay pending. This record lists where the 8.1.1 release notes are published, who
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
| P3 | docs.ed-fi.org, from [`Ed-Fi-Alliance-OSS/ed-fi-alliance-oss.github.io`](https://github.com/Ed-Fi-Alliance-OSS/ed-fi-alliance-oss.github.io): `odsApi_versioned_docs/version-8/whats-new/release-notes.md`, `whats-new-in-this-release.md` and `whats-new-in-prev-v8x-releases.md` | A new "Ed-Fi API v8.1.1 - Release Notes" section, "Case-Sensitive Property Names" scoped to 8.0 and 8.1.0, the PostgreSQL coverage from 3.2, and the AC 4 guidance from 5.6 (4.3). It links to the GitHub Release `v8.1.1` for the archive name, its SHA-256 and the qualification record, and does not repeat them | Pull request to that repository's `main`. Merging deploys the site: `.github/workflows/on-merge-main.yml` builds Docusaurus and deploys to GitHub Pages | One approving review, approval of the last push, the `license/cla` check, the two BIDI scan checks, and a squash merge queue. Code-owner review is on, but that repository's `CODEOWNERS` covers only `.github/**` (`@ed-fi-alliance-oss/ed-fi-tech`) |
| P4 | The 2.5 qualification record, in `docs/UPGRADE-8.1.1-PILOT.md` in this repository | The final-package qualification ("Final release qualification" section) | Pull request to `main` after the tag, because qualification runs on the published archive (2.5). P2 links to it at the commit that adds it. P3 links to the GitHub Release | As P1 |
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
   edits the release body to add the archive name, its SHA-256 and the record link (2.6b). The release
   body is the only place these three items are published.
5. **Corrections.** If verification finds the tagged upgrade guidance materially incorrect (2.6b), the
   pre-release is deleted with its tag (`gh release delete vX.Y.Z --cleanup-tag`), and the order
   restarts at step 1. Any other correction goes in the release body and the docs site.
6. **Promotion.** AC 2 qualification (2.5 on the published archive) is required before the flip, with
   no exception (4.5b). The release lead and the product owner may decide to promote while AC 4 is still
   open (D9). That exception does not extend to AC 2. Verify Release Readiness runs green, and then the
   release maintainer flips the release to a full release
   ([RELEASING.md, Check readiness](../../RELEASING.md#3-check-readiness)). The flip starts promotion:
   On Release promotes the packages and tags the images. The release is done when its Verify Release
   job succeeds and posts to Slack
   ([RELEASING.md, Watch On Release](../../RELEASING.md#5-watch-on-release)).
7. **The docs site (P3).** The pull request is opened for review once step 4.3 is approved. It is merged
   only after Verify Release succeeds, because the flip only starts promotion and the merge publishes the
   site. For comparison, the v8.1 documentation pull request (#692) was opened on 2026-10-20 and merged
   on 2026-11-06. The `v8.1.0` GitHub Release was published on 2026-11-05.
8. **Closure checkpoint (4.5c).** This follows promotion. It confirms that the docs-site text is
   published, links the GitHub Release, and agrees with the merged changelog and the release body.
   DMS-1739 closes here, and only once three things hold: 2.5 has passed, DMS-1774 is Done in Jira,
   and the final AC 4 evidence is complete.
9. **Follow-ups (P5).** The DMS-1738 report, if it is published after the tag.

## Owners and approvers

| Role | Responsible for | Who | Status |
| --- | --- | --- | --- |
| DMS-1739 assignee | The release-notes text and evidence; the 4.2 release-body draft; the 4.3 docs-site branch | DMS-1739 assignee in Jira (read 2026-12-15) | Confirmed |
| P1 and P4 reviewer | One approving review on this repository's pull requests | A reviewer with write access | **Pending:** not named |
| Release maintainer | Creating the tag, publishing and editing the release body (P2), recutting, flipping | A member of the release-tag ruleset bypass list | **Pending:** not named |
| `publishing` environment reviewer | Approving the On Release promotion jobs | The environment's required reviewers | **Pending:** not named |
| Release lead | Confirming the order (D1) and the release date; with the product owner, any decision to promote while AC 4 is open. AC 2 has no exception | Not named | **Pending** |
| Product owner | D3 (docs-site ownership), D5 (no spike figures), the release date; with the release lead, the AC 4 exception | Not named | **Pending** |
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
2. **Branch commits cited in evidence: fixed at the pre-PR provenance checkpoint, awaiting review.**
   Both repositories merge by squash, so commits on this branch are not on `main` after the merge. Six
   lines cited branch commits. Each now cites something that survives the merge: a repository path, or a
   full digest checked against the artifact. None relies on a branch name.

   | Line | Now cites |
   | --- | --- |
   | `performance/postgresql-tuning-changelog-trace.md:25` | The DMS-1332 row of `postgresql-tuning-coverage.md`, quoting the corrected wording |
   | `performance/postgresql-tuning-changelog-trace.md:46` | The DMS connection pools row of the same file, quoting the corrected wording |
   | `upgrade/qualification-order.md:77` | The draft runbook's git blob ID and its full SHA-256 |
   | `upgrade/catalog-checks/README.md:109` | The full SHA-256 of `api-schema-tools.dll`, which identifies the tested binary. It was built from the DMS-1739 worktree, whose source matched `194ab081c` |
   | `client-compatibility/results/candidate-dms-pre-8.1.1-alpha.0.63-additions-pgsql.md:15` | The repository path of `replay_additions.py` and its full SHA-256 |
   | `client-compatibility/results/candidate-dms-pre-8.1.1-alpha.0.63-mssql.md:28` | The same |

   This record names no branch commit either. A sweep of `docs/` and this folder finds no remaining
   citation of a commit that exists only on this branch.

## Decided at the step 3.6 review (2026-12-15)

- The destinations P1–P5 are approved.
- The archive name, its SHA-256 and the qualification record link go in the GitHub Release body. The
  docs site links to the release.
- The docs-site pull request merges after Verify Release succeeds. Docs-site publication is confirmed
  at the closure checkpoint, after promotion.
- AC 2 qualification is required before promotion. The release lead and product owner exception applies
  to AC 4 only.

## Not covered here

- Publishing to any destination, opening any pull request, or editing any release. Each needs its own
  approval (4.5a, 4.5b, 4.3).
- The docs-site checkout (D7), which waits for step 4.3.
- Any Jira change.
