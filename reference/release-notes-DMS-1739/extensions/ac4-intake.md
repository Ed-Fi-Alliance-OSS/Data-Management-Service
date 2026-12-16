# AC 4 intake: the DMS-1774 gate, ownership and build availability (step 5.1)

This record captures the state of the AC 4 inputs before any hash, DDL or database work starts. Every
Jira field below was read on 2026-12-15, and Jira times are US Central (UTC−6). GitHub facts were read
the same day. A decision or owner that no one has confirmed is marked **Pending**. This step changes no
code and posts nothing to Jira.

## The criterion

DMS-1739's description gained AC 4 in one edit, Jira change-history entry 543249 at 2026-12-15
15:58:38. The edit only adds these lines and removes none. DMS-1739's `updated` time is still
15:58:38, so the description has not changed since. Verbatim:

> ### 4. Document hash changes for extensions regenerated with MetaEd 4.10
>
> Complete [DMS-1774](https://edfi.atlassian.net/browse/DMS-1774) before closing this story. Include
> its guidance on effective schema hash changes and upgrade options in the published 8.1.1 release
> notes.

DMS-1739 is In Progress and assigned. DMS-1774 is its only sub-task.

## DMS-1774, the gate

| Field | Value |
| --- | --- |
| Summary | Document effective schema hash changes for extensions regenerated with MetaEd 4.10 in the 8.1.1 release notes |
| Status | Open |
| Assignee | **None** |
| Parent | DMS-1739 |
| Fix version | Ed-Fi API v8.1.1 (unreleased, release date 2027-01-15) |
| Sprint | API Platform Sprint 75 (active, 2026-12-15 to 2026-12-29). The ticket also lists the closed Sprint 74 |
| Created / updated | 2026-12-15 15:41:50 / 15:55:21 |
| Comments | None |
| Issue links | None |

**Description revisions.** The ticket was created at 15:41:50. Its change history then has three entries:

| Entry | Time | Change |
| --- | --- | --- |
| 543246 | 15:42:02 | Executive summary set |
| 543247 | 15:55:07 | Description edit. The paragraph that sent every changed hash to a fresh database or a validated migration became two options for keeping the database: defer the schema change, or adopt it after a compatible in-place migration and a re-stamp. A fresh database is kept for changes that re-stamping cannot take. The edit adds the sections "In-place migration guidance for the writer" and "Evidence and limits", and an acceptance criterion on both ways to keep the database |
| 543248 | 15:55:21 | Description edit. The last numbered migration step ("Verify the new fingerprint …") becomes a paragraph that starts "After re-stamping, verify …" |

The current description is the text after entry 543248. Its five acceptance criteria are the ones the
spec lists as AC4.a–AC4.e. The links in the description point at `main` or at commit URLs; the release
text links at the tag instead.

**The build behind DMS-1774's evidence.** The "Evidence and limits" section cites a "DMS-1726 Schema
Tools build" at commit `9c3f40d0616952295fa1e9c6f538bfcef1d4a9db`:

- That commit is the head of pull request #1532, which merged as `c568ba85a`. The commit was authored
  on 2026-12-15 at 15:55:09 UTC. The squash commit is dated 18:18:53 UTC, and the pull request merged
  at 19:54:53 UTC.
- It is not an ancestor of `main`. Its tree, `35429713d7e3ec8d55084eb0d3c55f18059aaabc`, is identical
  to the tree of `c568ba85a`.
- So DMS-1774's simulation ran on the same source that `main` and this branch now contain. The
  simulation's outputs are quoted in DMS-1774, not reproduced here. Steps 5.3 and 5.4 rebuild from
  the tag.

## METAED-1699, the generator fix

| Field | Value |
| --- | --- |
| Summary | Generate required properties for Domain Entity and Association extensions at the correct level in jsonSchemaForInsert |
| Status | Open, unresolved |
| Assignee | Assigned (2026-12-15 15:37:04) |
| Fix version | MetaEd 4.10, unreleased, with no release date in Jira. Version description: "MetaEd release to go with Data Standard 7.0". The fix version was changed from MetaEd 4.9 to 4.10 at 15:22:44 |
| Sprint | API Platform Sprint 75 (since 15:37:10) |
| Story points | 1 |
| Created / updated | 2026-12-14 16:27:33 / 2026-12-15 15:37:10 |
| Comments | None |
| Issue links | None |

**Build availability.** In `Ed-Fi-Alliance-OSS/MetaEd-js`:
- the latest release is `v4.9.0`, published 2026-10-30;
- the newest tags are `v4.9.0` and `v4.8.1-dev.*`, with no 4.10 tag;
- no pull request or commit mentions METAED-1699, and no branch name contains `1699` or `4.10`;
- the repository was last pushed on 2026-12-09, before METAED-1699 was created.

**As of December 15, no MetaEd 4.10 build or commit containing METAED-1699 was identified in the sources reviewed.** The release and commit that
contain it are **Pending**.

## Related tickets

| Ticket | State | Relevance |
| --- | --- | --- |
| [DMS-1726](https://edfi.atlassian.net/browse/DMS-1726) | Done, resolved 2026-12-15 12:46:35. Unassigned. No comments | Its change is on this branch: `git merge-base --is-ancestor c568ba85a HEAD` succeeds after the merge of `origin/main` at `ff4f4e68e`. Step 5.2 records what it changes for upgrade qualification |
| [DMS-1766](https://edfi.atlassian.net/browse/DMS-1766) | Open. **Unassigned**. Fix version Ed-Fi API v8.1.1 | Owns the final upgrade package and the public upgrade guide. One comment, 100999 (2026-12-11): "Remember to include end user documentation as part of this ticket" |

DMS-1739 has two comments, 100723 (2026-12-03) and 100847 (2026-12-07). Both predate AC 4 and do not
mention it. DMS-1774 and METAED-1699 have no comments.

## Open decisions

| # | Decision | State | Who decides |
| --- | --- | --- | --- |
| D8 | Who owns DMS-1774, and so who produces the evidence in steps 5.3–5.5 | **Pending.** DMS-1774 is unassigned. The recommendation is the DMS-1739 assignee; until then, 5.3–5.5 are written to also check another owner's delivery | Product owner, DMS-1739 assignee |
| D9 | What simulated evidence may support, and whether to ship while AC 4 is open | **Pending.** As of December 15, no MetaEd 4.10 build or commit containing METAED-1699 was identified in the sources reviewed. Until one is, H2b and H3 in step 5.3 and the After inputs of step 5.4 can use only DMS-1774's simulation, labelled "simulated". That supports a reviewed draft, not "verified" (AC4.e). Shipping 8.1.1 while AC 4 is open is for the release lead and the product owner | Release lead, product owner |
| — | DMS-1766 owner | **Pending.** Unassigned | Product owner |
| — | When MetaEd 4.10 is released relative to Ed-Fi API 8.1.1 | **Pending.** The MetaEd 4.10 version has no release date in Jira | MetaEd and release leads |

## Verification

- The Jira fields were read through the Jira API on 2026-12-15. The change-history entries are cited
  by ID.
- GitHub releases, tags, pull requests, commit search and branches were read with `gh` on
  2026-12-15.
- Tree identity: `git rev-parse c568ba85a^{tree} 9c3f40d06^{tree}` prints the same hash twice.
- Merge: `git merge-base --is-ancestor c568ba85a HEAD` exits 0.
