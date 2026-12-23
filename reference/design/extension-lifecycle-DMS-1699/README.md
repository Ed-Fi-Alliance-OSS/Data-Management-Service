# Extension Lifecycle (DMS-1699)

## Overview

Spike [DMS-1699](https://edfi.atlassian.net/browse/DMS-1699) designs how to add or update an extension in a DMS deployment that already exists.

Today this needs a new database and a full reload, and the Configuration Service does not load the extension's claims.
With this design, the operator runs one command and keeps the data, as in the ODS/API.

The decisions and the evidence are in [design.md](./design.md).
This file is the index.

## Approval

**Status: draft, not approved.**
The design must be approved before any ticket below is implemented.

| Date | Decision |
| --- | --- |
| 2026-12-17 | The spike owner chose the direction: change the existing database in place when the change only adds things |
| 2026-12-23 | The spike owner set the rule that ODS parity comes first, also where it goes against NFR-OPS-2 |
| | Team approval of the finished design |

**Points for reviewers.** These have the most effect or cost:

1. The design reverses product requirement NFR-OPS-2. The new text is in [PRD Change](./design.md#prd-change).
2. The tool creates two temporary reference databases to check its work, so the operator needs permission to create a database. See [Check 3](./design.md#check-3-real-database).
3. DMS never overwrites stored grants when an extension changes them. ODS does. See the [parity table](./design.md#parity-table).
4. v8.2 cannot remove an extension. The operator can only block part of it, with a SQL script. See [Stop Using an Extension](./design.md#stop-using-an-extension).
5. The first version refuses databases that use CDC. See [CDC](./design.md#cdc-d6).

## Documents

| Document | Covers |
| --- | --- |
| [design.md](./design.md) | The problem, ODS parity, the evidence, the decisions, the procedures and the rejected alternatives |
| [Story 01](./01-assign-core-resource-key-ids-first.md) | The core project always gets the first ids |
| [Story 02](./02-add-an-extension-to-an-existing-database.md) | The `ddl extend` command, for new extensions |
| [Story 03](./03-move-resource-key-ids-and-update-an-installed-extension.md) | Moved ids and additive updates |
| [Story 04](./04-update-an-extension-with-a-migration-script.md) | Updates that need a migration script |

## Tickets

| Ticket | Title | Points | Depends on | Status |
| --- | --- | --- | --- | --- |
| Story 01 | Assign core resource key ids first | 2 (suggested) | none | not filed |
| Story 02 | Add an extension to an existing database | 2 (suggested) | Story 01 | not filed |
| Story 03 | Move resource key ids and update an installed extension | 2 (suggested) | Story 02 | not filed |
| Story 04 | Update an extension with a migration script | 2 (suggested) | Story 03 | not filed |
| [DMS-1603](https://edfi.atlassian.net/browse/DMS-1603) | Add missing claims from fragment files at startup | 3 | This design | open, needs the text below |
| [DMS-1711](https://edfi.atlassian.net/browse/DMS-1711) | Enable the extensions on the Preview workload | 2 | Story 02, DMS-1603, DMS-1715 (done) | open, needs the text below |

**The points of the four stories are suggestions.** The team reviews them in sprint refinement.
Story 02 is the largest one. The reference databases and the extra catalog details were added to it after the first estimate, so look at it first.

**Why this order.**
Story 01 goes first, so `ddl extend` never has to know the old id order.
Story 02 is enough for DMS-1711, and it keeps the code that rewrites data in its own review, in story 03.
Story 04 uses the schema file check and the id move from story 03.
DMS-1603 changes only the Configuration Service, so it can run in parallel.

## Filing

The four stories are filed after the design is approved.
Each one gets the TL;DR of its draft as Executive Summary, and goes to the API Platform Refinement sprint.

| Link | |
| --- | --- |
| Blocks | Story 01 blocks 02, 02 blocks 03, 03 blocks 04, 02 blocks DMS-1711, DMS-1603 blocks DMS-1711, DMS-1715 blocks DMS-1711 |
| Relates | Each story relates to DMS-1699 |

## Proposed Ticket Changes

Nothing below is in Jira yet.
Each text is confirmed again before it is written there.

### DMS-1699: Executive Summary

Today it is a copy of the one in DMS-1603, and describes only the claims. New text:

> Adding or updating an extension in a running DMS deployment means creating a new database, reloading all the data and inserting the claims by hand.
> This spike designs how to do it in the existing database without losing data, as the ODS/API does, and splits the work into tickets.

### DMS-1603: Proposal and Acceptance Criteria

The Background stays. Three things change, for the reasons in [fact 5](./design.md#facts-that-shape-the-design):

1. The fragments are not applied to the stored hierarchy. The service composes base and fragments as today, and adds by name what the database does not have.
2. A new claim set gets all its grants, also those on claims that already exist.
3. The check uses `GET /v3/authorizationMetadata`, not `GET /management/current-claims`.

**New Proposal:**

> When the claims tables are already populated, compose the base claims and the fragments as the initial load does, and add to the stored claims only what is missing. The rules are in design.md of DMS-1699, "Claims Changes (D7)".
>
> - Resource claims: add each claim that comes from a fragment and is not stored, under the same parent, with its default strategies and grants. Compare names without case.
> - Claim sets: register each claim set that a fragment defines and that is not stored, as system-reserved, with all its grants, also those on claims that already exist.
> - Existing content: never change or remove a stored claim, default strategy, grant, override or claim set. If a fragment differs from what is stored, log a warning.
> - No wider access: if the result would give a claim set more access than a new deployment would, write nothing and log an error that names the claim and the claim set.
> - Metadata: at every startup, add the missing `dmscs.ResourceClaim` rows for the stored hierarchy.
> - Nothing to add: leave the hierarchy and its `LastModifiedDate` untouched.

**New Acceptance Criteria:**

> 1. New extension, existing deployment: with claims already loaded, adding an extension's fragment and restarting adds its claims. `GET /v3/authorizationMetadata` shows the access of each claim set that the fragment names, also on claims that existed before.
> 2. Running again is safe: another restart with the same fragments changes nothing, adds no duplicates, and leaves `LastModifiedDate` unchanged.
> 3. Admin changes survive: claim sets created or edited through the Management API are identical after the restart.
> 4. Changed fragments: a fragment that changes a stored claim or grant produces a warning, and the stored value is kept.
> 5. No wider access: a merge that would give a claim set more access than a new deployment is refused, and nothing is written. This covers an added claim and the grants of a new claim set.
> 6. Two instances: two instances that start together against one database both start, and leave one correct document with no duplicates and nothing lost. This includes a fragment that defines a new claim set, and missing `dmscs.ResourceClaim` rows.
> 7. Metadata: `GET /v3/resourceClaims` and claim-set edits work after a merge, and a restart repairs missing `dmscs.ResourceClaim` rows.
> 8. Invalid fragments: when claims are already stored, an invalid fragment, a missing claims directory or a conflict leaves them untouched, logs an error, and does not stop the service. The initial load keeps its behavior.
> 9. Switching from `Embedded` to `Hybrid` adds the fragment claims at the next start.
> 10. Documentation: `CLAIMS-LOADING-GUIDE.md`, `CONFIGURATION.md` and the operator guide are updated. The operator guide includes a tested SQL script for each engine that removes the claims of one extension.

**Tests to add to the ticket:**

> - Unit: a second run changes nothing, and a new claim set gets its grants on existing claims.
> - Unit: an extension claim under a stored Data Standard 6.1 `surveyDomain` does not give the API Publisher Reader access.
> - Unit: a new claim set with a grant on a stored domain is refused when the domain has a claim without children that only the database knows.
> - Integration on both engines: admin edits survive, and two instances that start together lose nothing. Include a fragment that defines a new claim set, because that insert can deadlock with the locks of migration `0043`.
> - Integration on both engines: `/v3/resourceClaims` and claim-set edits work after a merge, and a restart repairs missing `dmscs.ResourceClaim` rows. Two instances that start together with missing rows both start, and each claim ends with one row.
> - Integration on both engines: a merge moves `LastModifiedDate` forward, also after waiting for another instance.
> - Integration: an invalid fragment leaves the hierarchy and `LastModifiedDate` unchanged, logs an error, and the service starts.
> - Integration on both engines: the SQL script removes the claims of one extension and nothing else.

### DMS-1711: Method and Dependencies

Add this section, and link story 02 and DMS-1715 as blockers:

> **Method from DMS-1699**
>
> - Database: after the template restore, run `api-schema-tools ddl extend` on each data database, once per tenant. Pass the core, Sample and Homograph packages in the same run. In two runs, the second one moves ids and story 02 refuses it.
> - The database administrator must be able to create databases, because the command creates two temporary ones. The template must be built after DMS-1715 if the administrator is not a superuser.
> - The command can run in the release pipeline without a manual step. The restored database has no writers yet, so the pipeline can pass `--offline-writer-admission closedAndDrained`.
> - Claims: change `ClaimsSource` from `Embedded` to `Hybrid`, and put `004-sample-extension-claims.json` and `005-homograph-extension-claims.json` in the claims directory. The next start adds them (DMS-1603).
> - The two fragments grant the new Sample and Homograph domains only to the claim set `EdFiSandbox`. Check which claim set the demonstration keys use.

The paragraph that starts with "If DMS-1699 concludes that an extension cannot be added" can be removed, because it can be added.
