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
| 2026-12-23 | The spike owner decided that the reference database, stored grants and unwanted extensions follow ODS |
| 2026-12-23 | The spike owner decided that a new fragment moves a stored claim to another parent, as an ODS script does |
| 2026-12-23 | The spike owner decided that version 8.2 needs story 03, so that extensions can be added on Data Standard 5.2 |
| 2026-12-23 | The spike owner decided that `Hybrid` becomes a supported claims mode for production, for deployments with extensions |
| 2026-12-23 | The spike owner split the old story 03 in two: moved ids (03) and updates of an installed extension (04). Both are planned for version 8.2. |
| 2026-12-31 | The spike owner decided that a claims merge is refused when it would give new access to a stored system-reserved claim set that no file defines any more. ODS would let the claim set inherit the access. |
| 2026-12-31 | The spike owner decided that the fresh database procedure copies the data once, and that clients have no access until the switch, not even to read. Both versions share the Configuration Service. A shorter outage needs its own story. |
| 2026-12-31 | The spike owner decided that story 02 must run that procedure once by hand on PostgreSQL |
| | Team approval of the finished design |

**Points for reviewers.** These have the most effect or cost:

1. The design reverses product requirement NFR-OPS-2. The new text is in [PRD Change](./design.md#prd-change).
2. The tool needs an empty reference database to check its work. It creates a temporary one, or the operator provides one. See [Check 3](./design.md#check-3-real-database).
3. Each claims fragment is applied once, and a new fragment overwrites the grants that it names and moves a claim that it puts under another parent. This is what ODS does, but it changes what DMS-1603 says today. See [Claims Changes](./design.md#claims-changes-d7).
4. Story 06 adds the ODS setting `ExcludedExtensions`. It was not prototyped, and FR-SCHEMA-5 needs an exception for it. See [Exclude an Extension](./design.md#exclude-an-extension-d11).
5. The first version refuses databases that use CDC. See [CDC](./design.md#cdc-d6).
6. `Hybrid` becomes a supported claims mode for production. Today the claims guide says that it is for development and testing. See [Startup Behavior](./design.md#startup-behavior).

## Documents

| Document | Covers |
| --- | --- |
| [design.md](./design.md) | The problem, ODS parity, the evidence, the decisions, the procedures and the rejected alternatives |
| [Story 01](./01-assign-core-resource-key-ids-first.md) | The core project always gets the first ids |
| [Story 02](./02-add-an-extension-to-an-existing-database.md) | The `ddl extend` command, for new extensions |
| [Story 03](./03-move-resource-key-ids.md) | New extensions that move ids |
| [Story 04](./04-update-an-installed-extension.md) | Additive updates of an installed extension |
| [Story 05](./05-update-an-extension-with-a-migration-script.md) | Updates that need a migration script |
| [Story 06](./06-exclude-an-extension-from-the-api.md) | The `ExcludedExtensions` setting |

## Tickets

| Ticket | Title | Points | Depends on | Status |
| --- | --- | --- | --- | --- |
| Story 01 | Assign core resource key ids first | 2 (suggested) | none | not filed |
| Story 02 | Add an extension to an existing database | 2 (suggested) | Story 01 | not filed |
| Story 03 | Move resource key ids | 2 (suggested) | Story 02 | not filed |
| Story 04 | Update an installed extension | 2 (suggested) | Story 03 | not filed |
| Story 05 | Update an extension with a migration script | 2 (suggested) | Story 04 | not filed |
| Story 06 | Exclude an extension from the API | 3 (suggested) | none | not filed |
| [DMS-1603](https://edfi.atlassian.net/browse/DMS-1603) | Add missing claims from fragment files at startup | 3 | This design | open, needs the text below |
| [DMS-1711](https://edfi.atlassian.net/browse/DMS-1711) | Enable the extensions on the Preview workload | 2 | Story 02, DMS-1603, DMS-1715 (done) | open, needs the text below |

**The points of the six stories are suggestions.** The team reviews them in sprint refinement. Four need a closer look:

- Story 02: the reference database, the extra catalog details and the manual run of the fresh database procedure were added after the first estimate.
- Story 05: the correction of the rows that only triggers write, the drop of old triggers, the new triggers before the script and the check of the document cache were added after the first estimate.
- Story 06: it was not prototyped.
- DMS-1603: the journal, the overwrite rule, the move to another parent, the initial load in one transaction and the property-based test were added after its 3 points were set.

**Why this order.**
Story 01 goes first, so `ddl extend` never has to know the old id order.
Story 02 is enough for DMS-1711, because Preview uses Data Standard 6.1. It keeps the code that rewrites data in its own review, in story 03.
Version 8.2 needs both stories. On Data Standard 5.2, the default deployment and the templates contain TPDM, so story 02 alone refuses most new extensions.
Story 04 comes after story 03, because an update often moves ids. Story 05 uses the schema file check from story 04.
Stories 04 and 05 are also planned for version 8.2. If time is short, they are the ones that can move to a later release. Until then, an update of an installed extension needs a fresh database.
DMS-1603 changes only the Configuration Service, and story 06 changes only the DMS API, so both can run in parallel.

## Filing

The six stories are filed after the design is approved.
Each one gets the TL;DR of its draft as Executive Summary, and goes to the API Platform Refinement sprint.

| Link | |
| --- | --- |
| Blocks | Story 01 blocks 02, 02 blocks 03, 03 blocks 04, 04 blocks 05, 02 blocks DMS-1711, DMS-1603 blocks DMS-1711, DMS-1715 blocks DMS-1711 |
| Relates | Each story relates to DMS-1699 |

## Proposed Ticket Changes

Nothing below is in Jira yet.
Each text is confirmed again before it is written there.

### DMS-1699: Executive Summary

Today it is a copy of the one in DMS-1603, and describes only the claims. New text:

> Adding or updating an extension in a running DMS deployment means creating a new database, reloading all the data and inserting the claims by hand.
> This spike designs how to do it in the existing database without losing data, as the ODS/API does, and splits the work into tickets.

### DMS-1603: Proposal and Acceptance Criteria

The Background stays. Four things change. The first three are the reasons in [fact 5](./design.md#facts-that-shape-the-design), and the last one is ODS parity:

1. The fragments are not applied to the stored hierarchy. The service composes base and fragments as today, and compares the result with the database by name.
2. A new claim set gets all its grants, also those on claims that already exist.
3. The check uses `GET /v3/authorizationMetadata`, not `GET /management/current-claims`.
4. Each fragment is applied once, overwrites the grants that it names, and moves a claim that it puts under another parent. Today the ticket says that stored claims and grants never change.

The title and the Executive Summary say "add missing claims at every startup". They change to match:

> **Title:** Apply new claims fragments at Configuration Service startup, even when claims are already loaded
>
> **Executive Summary:** The Configuration Service loads claims from fragment files only into an empty database, so adding an extension to an existing deployment means inserting its claims manually.
> This change applies each new fragment file once at startup, as the ODS/API does with its scripts, and keeps the changes that administrators make afterward.

**New Proposal:**

> When the claims tables are already populated, compose the base claims and the fragments as the initial load does, and apply to the stored claims the fragments that were not applied before. The rules are in design.md of DMS-1699, "Claims Changes (D7)".
>
> - Applied once: a new table, `dmscs.ClaimsFragmentJournal`, records the path, the content and the time of each applied fragment. The path is relative to the claims directory, with `/` as the separator, because fragments are also read from subfolders. A fragment that is in the journal is not applied again. If its content changed, compose with the content from the journal, also when another fragment is applied, and log a warning that it needs a new file name or folder.
> - Resource claims: add each claim that a new fragment sets and that is not stored, under the same parent, with its default strategies and grants. Compare names without case.
> - Moves: if a claim that a new fragment sets is stored under another parent, move it to the parent in the fragment, with the claims below it and its stored grants. Log the old and the new parent. A fragment cannot move a core claim: if a claim that it sets is twice in the composed document, write nothing and log an error.
> - Claim sets: register each claim set that a new fragment defines and that is not stored, as system-reserved. After the merge, every claim set that a new fragment names must be system-reserved, also one that a parent only lists in `claimSets[]`. If the stored claim set is not system-reserved (a user created it), or if no claim set has that name, write nothing and log an error that names the fragment, the claim and the claim set. In the first merge after an upgrade, check only what the merge adds.
> - Grants: overwrite the default strategies and the grants that a new fragment sets, also on claims that already exist. Log the old values. Change nothing else. If the base claims already have a grant for that claim set on that claim, the composer skips the new one: keep the stored grant, and log a warning that names the fragment, the claim, the claim set and the stored grant. If another fragment has it with other values, write nothing and log an error that names both files. Do the same for a grant on a claim that is not in the database and that no new fragment adds. If a new fragment lists a claim and no longer has a grant or the default strategies that are stored on it, keep them and log a warning.
> - No wider access: after the merge, a claim set may have only access (a claim, an action and its strategies) that it had before the merge, or that the composed document gives it. If not, write nothing and log an error that names the claim and the claim set. Check every claim set in the composed document and every system-reserved one in the database, also when no file defines it any more. Do not check a claim set that a user created, or a parent that the merge left without children.
> - Claim set names: when claims are stored, a new fragment that defines a claim set must have a top-level `name`. Without one, write nothing and log an error, because the claim set would take the new file name.
> - Incomplete fragments: if the composer cannot apply a new fragment completely (`ClaimsCompositionDiagnostic.IsIncomplete`), for example because it grants access to a claim that does not exist, write nothing and log an error that names the fragment, the claim and the claim set. The first merge after an upgrade only logs it.
> - Base claims: the initial load, `reload-claims` and the first merge also record one journal entry for the base claims, even without fragments. An empty journal therefore means that the claims were stored before the journal existed.
> - Reload: `reload-claims` deletes all the journal entries and writes the new ones, because it replaces the stored document. `upload-claims` does not change the journal.
> - One transaction: the journal always changes in the same transaction as the hierarchy, in the merge, in the initial load and in `reload-claims`. The initial load saves the claim sets, the hierarchy, the metadata rows and the journal in one transaction, with the same locks as the merge, and checks after the locks that there is still no hierarchy. It also completes a database where an older release saved claim sets but no hierarchy.
> - Upgrade: when claims are stored and the journal is empty, only add. Add the missing claims, and the missing claim sets with their grants. Overwrite and move nothing, log each difference, and then record every fragment. In `Embedded`, when claims are stored and the journal is empty, the service adds only the entry for the base claims.
> - Metadata: add the `dmscs.ResourceClaim` rows of the added claims in the same transaction as the merge. If one of these claims has no row with exactly its name before the commit, write nothing and log an error that names it. At every startup, also add the rows that are still missing for the stored hierarchy. A stored claim that cannot get a row is logged and does not stop the service. On SQL Server, the insert must not cut a long name.
> - Claim names: `ClaimsValidator` refuses a claim name when its `string.Length` is more than 255, because `dmscs.ResourceClaim` cannot store it. Do not use `maxLength` in the JSON schema, because it counts visible characters and accepts longer names. It also refuses a document that has the same claim twice, ignoring case.
> - Failed writes: if the database refuses a write of the merge, roll back, log an error, and start with the stored claims.

**New Acceptance Criteria:**

> 1. New extension, existing deployment: with claims already loaded, adding an extension's fragment and restarting adds its claims. `GET /v3/authorizationMetadata` shows the access of each claim set that the fragment names, also on claims that existed before.
> 2. Applied once: another restart with the same fragments changes nothing, adds no duplicates, and leaves `LastModifiedDate` unchanged.
> 3. Admin changes survive: claim sets, claims and grants that are created, edited or removed after a fragment was applied are identical after a restart.
> 4. Changed fragments: a fragment with changed content and the same path changes nothing and logs a warning, also when a new fragment is applied in the same start.
> 5. New version: a fragment with a new path overwrites the grants that it names, and only those. A grant that the base claims already have on that claim, for the same claim set, stays as it is, and a warning names it. A stored grant that the new fragment no longer has also stays, with a warning. A claim that it puts under another parent moves there, with the claims below it. The log lists the old values and the old parent.
> 6. No wider access: a merge is refused, and nothing is written, when it would give a claim set access that it did not have before and that a new deployment would not give it. Access means a claim, an action and its strategies. This covers an added claim, a moved claim and the claims below it, and the grants and default strategies that a fragment sets on stored claims. It covers every claim set that the files define and every system-reserved claim set in the database, also when no file defines it any more. It does not cover a claim set that a user created.
> 7. Two instances: two instances that start together against one database both start, also when its claims tables are empty, and leave one correct document with no duplicates and nothing lost. This includes a fragment that defines a new claim set, and missing `dmscs.ResourceClaim` rows.
> 8. Metadata: `GET /v3/resourceClaims` and claim-set edits work after a merge, and a restart repairs missing `dmscs.ResourceClaim` rows. A merge never saves a claim without its row. A stored claim that cannot get a row is logged by name, and the service starts.
> 9. Invalid fragments: when claims are already stored, an invalid fragment, a claim name of more than 255 characters, a claim that is twice, two fragments with different grants for the same claim set on the same claim, a grant on a claim that the database does not have, a new fragment that defines a claim set without a top-level `name`, a new fragment that cannot be applied completely (such as one with a grant on a claim that does not exist), a claim set name that a user already took, a grant to a claim set that a user created or that does not exist, a missing claims directory, a write that the database refuses, or another conflict leaves the claims and the journal untouched, logs an error, and does not stop the service. The initial load keeps its behavior, and the first merge after an upgrade only logs an incomplete fragment.
> 10. Journal: the initial load and `reload-claims` record the fragments that they apply, and `reload-claims` first deletes the old entries. The journal and the hierarchy change in one transaction. An initial load that fails leaves nothing, and the next start loads again. A fragment that was dropped because of an error is not recorded. The first merge after an upgrade adds the claims and claim sets that are missing, logs the other differences, and does not overwrite edits that were made before the journal existed.
> 11. Switching from `Embedded` to `Hybrid` applies the fragments in full at the next start, also on an upgraded deployment that started once in `Embedded` after the upgrade.
> 12. Documentation: `CLAIMS-LOADING-GUIDE.md`, `CONFIGURATION.md` and the operator guide are updated. The claims guide says that `Hybrid` is supported in production, for deployments with extensions.

**Tests to add to the ticket:**

> - Unit: a second run changes nothing, and a new claim set gets its grants on existing claims.
> - Unit: a fragment with changed content and the same path changes nothing, and one with a new path overwrites only what it names.
> - Unit: an applied fragment that was edited in place, together with a new fragment. One edit adds a grant on a claim that the new fragment adds, and another adds a grant that the new fragment also has. The result is the same as without the edit, and the journal keeps the old content.
> - Property-based, with CsCheck: random sequences of the changes in "Claims State and Failure Matrix" of design.md. After every start, rules 2 to 6 of that section hold. Remove one rule at a time to prove that the test finds it. The model in `reference/spikes/DMS-1699/experiments/ClaimsMergeModel` shows the changes and the checks. It is not the implementation.
> - Unit: an old and a new file of the same fragment, with different grants on a stored claim, are refused. After the old file is removed, the next start applies the new one.
> - Unit: after `upload-claims` without the claims of an applied fragment, a new fragment with a grant on one of them is refused, and the error names the claim.
> - Unit: a new fragment without a grant and without the default strategies that are stored changes neither, and logs a warning for each.
> - Unit: `ClaimsValidator` refuses a document with the same claim twice, also when only the case differs. `reload-claims` with such files changes nothing.
> - Unit: the first merge after an upgrade fails, and a new file is added. The error says that the file will only be recorded.
> - Unit: two fragments with the same file name in different folders are both applied.
> - Unit: a fragment that grants a claim set access to a claim where the base claims already have a grant for it changes nothing, and logs a warning.
> - Unit: a fragment with a new path moves a stored claim to another parent, with the claims below it and an administrator's grant on it. A move that gives a claim set more access than a new deployment is refused. A move that leaves the old parent without children is accepted.
> - Unit: when claims are stored, a new fragment that defines a claim set without a top-level `name` is refused, and nothing is written.
> - Unit: a new fragment with one valid grant and one grant on a claim that does not exist is refused, and nothing is written. The same problem in a fragment that was applied before does not stop a new one. With an empty journal, the fragment is recorded and a warning is logged.
> - Unit: a new parent with a grant to a claim set that does not exist is refused, and nothing is written. With an empty journal, a fragment whose parent is already stored with a grant to a claim set that a user created does not stop the merge.
> - Unit: a fragment that lists a core claim under another parent, an old and a new fragment file with the same claim, and a parent below the claim that moves are refused, and nothing is written.
> - Unit: an extension claim under a stored Data Standard 6.1 `surveyDomain` does not give the API Publisher Reader access.
> - Unit: a stored system-reserved claim set that no file defines has a grant on the parent of a new claim. The merge is refused, and the hierarchy and the journal do not change. After a fragment defines the claim set again, the merge is accepted. The same grant on a claim set that a user created does not stop the merge.
> - Unit: a new claim set with a grant on a stored domain is refused when the domain has a claim without children that only the database knows.
> - Unit: the same domain, and a fragment with a new path that changes only the strategy of a stored grant on it. The merge is refused, and the hierarchy and the journal do not change. Repeat it with a changed default strategy. When the fragment also lists that claim, the merge is accepted.
> - Integration on both engines: admin edits survive, a removed claim stays removed, and two instances that start together lose nothing. Include a fragment that defines a new claim set, because that insert can deadlock with the locks of migration `0043`.
> - Integration on both engines: `/v3/resourceClaims` and claim-set edits work after a merge, and a restart repairs missing `dmscs.ResourceClaim` rows. Two instances that start together with missing rows both start, and each claim ends with one row.
> - Unit: `ClaimsValidator` accepts a claim name with a `string.Length` of 255 and refuses 256. Include a name that ends in `e` and a combining accent (U+0301), and one that ends in a character outside the basic plane (U+10400).
> - Integration on both engines: with claims stored, a fragment with a claim name of 256 characters, once with ASCII only and once with each of the two Unicode names above. Nothing is written, the error names the claim, and the service starts. After the name is fixed at the same path, the next start applies the fragment.
> - Integration on both engines: with claims stored, a new fragment with one valid grant and one grant on a claim that does not exist. The hierarchy, `LastModifiedDate` and the journal do not change, and the service starts. After the claim name is corrected at the same path, the next start applies both grants.
> - Integration on both engines: a failure in the metadata insert of a merge rolls back the claim sets, the hierarchy and the journal, logs an error, and the service starts.
> - Integration on PostgreSQL: with claims stored, a fragment with a NUL character (U+0000) in a claim name. Nothing is written, an error is logged, and the service starts.
> - Integration on both engines: the stored hierarchy has a claim name of 256 characters. The service starts, logs the name, and adds the other missing rows.
> - Integration on both engines: a merge moves `LastModifiedDate` forward, also after waiting for another instance.
> - Integration on both engines: stored claims with an empty journal, as after an upgrade. Include a fragment that only grants a new claim set on stored claims, which must be created, and a fragment with one missing claim and one edited grant, which must keep the edit.
> - Integration on both engines: stored claims with an empty journal, and the service starts in `Embedded`. Only the entry for the base claims is added. After the change to `Hybrid`, a fragment that grants access to a new claim and to a stored claim gets both grants.
> - Integration on both engines: a new deployment without fragments gets its first fragment later. The fragment overwrites the grants that it names, because the journal is not empty.
> - Integration on both engines: with two tenants, one of them has a claim set with the name that a new fragment defines. Nothing is written, and the error names the claim set. Repeat it with a fragment that has only a new parent, with a grant to that claim set: the hierarchy and the journal do not change.
> - Integration: `reload-claims` with an invalid fragment stores the base claims and leaves only their entry in the journal. After the file is fixed at the same path, the next start applies it.
> - Integration on both engines: `reload-claims` with an invalid fragment, once with a failure in the metadata insert after the commit, and once with a failure in the journal write. In the first case, the stored claims are the base claims and the journal has only their entry. In the second, the old claims and the old journal stay.
> - Integration on both engines: in the initial load, the first journal insert fails. The service stops, and the claims tables are empty. The next start with the same files does one complete load. Two instances that start together on empty tables also do one load. A database with claim sets and no hierarchy gets the complete load.
> - Integration: an invalid fragment leaves the hierarchy, `LastModifiedDate` and the journal unchanged, logs an error, and the service starts.

### DMS-1711: Method and Dependencies

Add this section, and link story 02 and DMS-1715 as blockers:

> **Method from DMS-1699**
>
> - Database: after the template restore, run `api-schema-tools ddl extend` on each data database, once per tenant. Pass the three packages (core, Sample and Homograph) in the same run. If Sample is added first, adding Homograph later moves ids and story 02 refuses it.
> - The template and the schema tool must be of the same release. The command refuses a template whose tables do not match its release.
> - The command needs an empty reference database. The administrator must be able to create databases, or the pipeline passes one with `--reference-connection-string`. The template must be built after DMS-1715 if the administrator is not a superuser.
> - The command can run in the release pipeline without a manual step. The restored database has no writers yet, so the pipeline can pass `--offline-writer-admission closedAndDrained`.
> - Claims: change `ClaimsSource` from `Embedded` to `Hybrid`, set `ClaimsOptions:ClaimsDirectory`, and put `004-sample-extension-claims.json` and `005-homograph-extension-claims.json` in that directory. The next start adds them (DMS-1603).
> - The two fragments grant the new Sample and Homograph domains only to the claim set `EdFiSandbox`. Check which claim set the demonstration keys use.

The paragraph that starts with "If DMS-1699 concludes that an extension cannot be added" can be removed, because it can be added.
