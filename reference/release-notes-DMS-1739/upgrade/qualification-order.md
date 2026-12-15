# Ed-Fi API 8.1.1 upgrade: order of freeze, package, qualification and link

**Draft for confirmation (step 2.4).** This record proposes the order in which the 8.1.1 upgrade
procedure and package become a qualified release artifact. It changes no code and no procedure.

| Confirmation | Status |
| --- | --- |
| DMS-1766 owner | **Pending.** On 2026-12-15, [DMS-1766](https://edfi.atlassian.net/browse/DMS-1766) was Open and unassigned. |
| Release lead | **Pending** |
| Who leads the qualification run (open decision D6) | **Pending.** The proposal is one joint run, led by the DMS-1766 owner using the DMS-1739 checklist. |

The [release dependencies](release-dependencies.md) record lists what the final package must
contain. The runbook is [`docs/UPGRADE-8.1.1.md`](../../../docs/UPGRADE-8.1.1.md).

## Proposed order

1. **Complete the utility.** DMS-1766 finishes the utility's final behavior, including how it
   installs and verifies the 8.1.1 stamp triggers. Every value the runbook marks
   **Pending qualification** is settled.
2. **Freeze the runbook.** One commit on `main` holds the final text of `docs/UPGRADE-8.1.1.md`.
   Record that commit and the SHA-256 of the file in that commit.
3. **Build and identify the exact package bytes.** DMS-1766 builds the package from a commit that
   contains the frozen runbook unchanged. Record:
   - the archive name and the archive's SHA-256;
   - the SHA-256 of the packaged `UPGRADE-8.1.1.md`, which must equal the frozen digest;
   - the SHA-256 of the utility DLL and of `package-inventory.json`;
   - the service builds the package targets, from its release inventory.

   Publish the archive with its checksum file next to it (`<archive>.sha256`, readable by
   `sha256sum --check`). The release notes publish the same digest.
4. **Qualify those bytes.** Run step 2.5 on the published archive after checking it against its
   checksum file. Use the service builds that match the package's release inventory:
   - Ed-Fi API, SchemaTools and Configuration Service versions;
   - image index digests;
   - ApiSchema packages.

   Follow the packaged copy of the runbook as written, including the backup set, the catalog
   checks and the rollback decision. DMS-1766 and DMS-1739 run one joint qualification.
5. **Replace and requalify on any change.** A change to the runbook or the utility produces a
   replacement package. Steps 2 to 4 then repeat for the replacement. Evidence from superseded bytes
   is not reused, even if the archive name stays the same.
6. **Link the tested procedure.** The 8.1.1 release notes (step 2.6) link:
   - the runbook at the release tag, whose file digest must equal the frozen digest;
   - the package name and its SHA-256;
   - the qualification record.

## Identifiers to record

| Identifier | How to compute it | Recorded in | Value now |
| --- | --- | --- | --- |
| Frozen runbook commit | The commit on `main` that freezes `docs/UPGRADE-8.1.1.md` | This record, then the qualification record | Not frozen |
| Frozen runbook digest | `git show <commit>:docs/UPGRADE-8.1.1.md \| sha256sum` | Same | Not frozen. For reference, the current draft at `f6dcd12bc` is `5b1d07f55cd28e32644ef553b101bad2fc8d605d7fbb3315e709714757309e`. It changes with any edit. |
| Package source commit | The commit DMS-1766 builds from. It must contain the frozen runbook unchanged. | Qualification record | Not built |
| Archive name and SHA-256 | `sha256sum <archive>` | `<archive>.sha256` next to the archive, the qualification record and the release notes | Not built |
| Packaged runbook digest | SHA-256 of `UPGRADE-8.1.1.md` inside the extracted package | Qualification record | Not built |
| Utility DLL and package inventory digests | SHA-256 of `EdFi.DmsConfigurationService.Upgrade811.dll` and `package-inventory.json` | Qualification record | Not built |
| Matching service builds | Versions and image index digests from the package's release inventory | Qualification record | Not built |

## Why this order

- **The package contains the runbook.** The pilot package verifier compares the packaged
  `UPGRADE-8.1.1.md` with the source file before archiving. Any runbook edit therefore changes the
  package bytes, even when the utility code is unchanged.
  [Package verifier](../../../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/Verify-PilotPackage.ps1)
- **Names do not identify bytes.** The pilot record qualified `upgrade811-pilot-school-years.tar.gz`
  under two different SHA-256 values, `462161c6…` and later `a7b36671…`. Only the digest, kept next
  to the archive, identifies what was tested.
  [Pilot qualification record](../../../docs/UPGRADE-8.1.1-PILOT.md)
- **The runbook's digest is not yet in the package inventory.** The pilot `package-inventory.json`
  lists the assemblies, the utility, the target builds, the ApiSchema version, the CDC worker and
  the CMS providers. The runbook's digest is checked at build time but not recorded. This record
  proposes that DMS-1766 add it, so that the packaged runbook can be matched to the frozen digest
  from the package alone. That is a utility change and needs separate approval.
- **Qualification proves the published bytes.** Building, checking and qualifying the same archive
  closes the gap the interim pilot left open. The pilot qualified a target that predates the
  DMS-1723 and DMS-1017 trigger changes.

## Not covered here

- Posting this record to DMS-1766, or changing any Jira issue. Both need separate approval.
- Any change to the utility, the package verifier or the runbook.
- The qualification itself (step 2.5) and the release-notes link (step 2.6).
