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

The Ed-Fi API release has two stages. Publishing the GitHub Release `v8.1.1` as a pre-release
creates the tag and starts the builders, and flipping it to a full release promotes the packages
and images. The tag therefore comes before the service builds exist, and before any upgrade
package built against them. The upgrade package is not in the release manifest, so the release
builders do not produce it. [Release process](../../../RELEASING.md) ·
[Release manifest](../../../eng/ci/release-manifest.psm1)

1. **Complete the utility.** DMS-1766 finishes the utility's final behavior, including how it
   installs and verifies the 8.1.1 stamp triggers. Every value the runbook marks
   **Pending qualification** is settled.
2. **Freeze the runbook text.** One commit on `main` holds the final text of
   `docs/UPGRADE-8.1.1.md`. Record that commit and the SHA-256 of the file in that commit. The
   release tag's commit must contain this file unchanged.
3. **Tag the release.** Publish the GitHub Release `v8.1.1` as a pre-release, as `RELEASING.md`
   describes. The builders then produce the tagged service builds: the Ed-Fi API, SchemaTools and
   Configuration Service packages and images.
4. **Build and identify the exact package bytes.** DMS-1766 builds the package against the tagged
   service builds, from a commit that contains the frozen runbook unchanged. That is the tag's
   commit, or a later one if the package must pin the digests of the tagged builds. Record:
   - the archive name and the archive's SHA-256;
   - the SHA-256 of the packaged `UPGRADE-8.1.1.md`, which must equal the frozen digest;
   - the SHA-256 of the utility DLL and of `package-inventory.json`;
   - the service builds the package targets, from its release inventory.

   Publish the archive with its checksum file next to it (`<archive>.sha256`, readable by
   `sha256sum --check`).
5. **Qualify those bytes.** Run step 2.5 on the published archive after checking it against its
   checksum file. Use the tagged service builds that match the package's release inventory:
   - Ed-Fi API, SchemaTools and Configuration Service versions;
   - image index digests;
   - ApiSchema packages.

   Follow the packaged copy of the runbook as written, including the backup set, the catalog
   checks and the rollback decision. DMS-1766 and DMS-1739 run one joint qualification. The
   proposal is to finish it before the release is flipped to a full release.
6. **Publish the evidence.** Add the archive name, its SHA-256 and a link to the qualification
   record to the GitHub release body, or to the public release notes. Keep the checksum file next
   to the archive. The tagged changelog does not contain the archive digest, because the tag comes
   before the archive exists. It links to the GitHub Release `v8.1.1` and the runbook, where the
   evidence is published.
7. **Replace and requalify on any change.**
   - A change to the utility produces a replacement package, and steps 4 to 6 repeat.
   - A change to the runbook after it is frozen also requires a new freeze. If the tag already
     exists, its runbook no longer matches the package. The release is then cut again from a
     commit with the new frozen text: before the flip, `RELEASING.md` deletes the pre-release
     together with its tag. Steps 2 to 6 repeat.
   - Evidence from superseded bytes is not reused, even if the archive name stays the same.

### Effect on step 2.6

The spec's step 2.6 has the changelog name the package and its digest. Under this order, the
`docs/changelog/8.1.1.md` entry in the tagged commit instead links to the runbook and to the GitHub
Release `v8.1.1`. The package name, digest and qualification record appear in the release body or
the public release notes after qualification.

## Identifiers to record

| Identifier | How to compute it | Recorded in | Value now |
| --- | --- | --- | --- |
| Frozen runbook commit | The commit on `main` that freezes `docs/UPGRADE-8.1.1.md` | This record, then the qualification record | Not frozen |
| Frozen runbook digest | `git show <commit>:docs/UPGRADE-8.1.1.md \| sha256sum` | Same | Not frozen. For reference, the draft this record was written against (git blob `5d61c64823cc1feda9814836af13ab820c03766a`) is `5b1d07f5f55cd28e32644ef553b101bad2fc8d605d7fbb3315e709714757309e`. It changes with any edit. |
| Release tag and tagged service builds | The `v8.1.1` tag commit; the versions and image index digests the builders produce | Qualification record | Not tagged |
| Package source commit | The commit DMS-1766 builds from. It must contain the frozen runbook unchanged. | Qualification record | Not built |
| Archive name and SHA-256 | `sha256sum <archive>` | `<archive>.sha256` next to the archive, the qualification record, and the GitHub release body or public release notes | Not built |
| Packaged runbook digest | SHA-256 of `UPGRADE-8.1.1.md` inside the extracted package | Qualification record | Not built |
| Utility DLL and package inventory digests | SHA-256 of `EdFi.DmsConfigurationService.Upgrade811.dll` and `package-inventory.json` | Qualification record | Not built |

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
