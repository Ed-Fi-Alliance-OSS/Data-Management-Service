---
jira: not filed
source_spike: DMS-1699
points: 3 (suggested)
---

# Story: Exclude an Extension From the API

## TL;DR

The ODS/API has a setting that hides an installed extension and keeps its data. DMS has no way to do this.
This story adds the same setting, so an operator can stop offering an extension without touching the database.

## Description

This story adds `AppSettings:ExcludedExtensions`, a comma-separated list of project names.
The extension's package stays loaded, so the schema hash and the database do not change.

DMS profiles already hide `_ext` members when reading, and keep the hidden data when writing.
The story reuses that code.

**No other story depends on this one**, and DMS-1711 does not need it.
It was not prototyped, so its size is the least certain of the six.

The design is in [design.md, Exclude an Extension](./design.md#exclude-an-extension-d11).

## Acceptance Criteria

**Setting**

- `AppSettings:ExcludedExtensions` is empty by default, and DMS then behaves as before.
- Names are compared without case.
- A name that is not an installed extension logs a warning, and DMS starts.
- The core project cannot be excluded. DMS does not start, and the message names the setting.

**API, with an extension excluded**

- Its resources, and their Change Queries endpoints, answer 404.
- The API root, the OpenAPI documents, the dependencies, `/metadata/xsd` and `/oauth/token_info` do not list it.
- `/metadata/xsd` does not serve its files. The files come from a different provider than the list, so both must change.
- A core resource is returned without the extension's `_ext` data, from the database and from the document cache.
- A write to a core resource ignores the extension's `_ext` data, without an error.
- An update of a core resource keeps the stored extension data.
- The rules also apply when the request uses a profile.
- A profile that names an excluded extension stays valid. Its other rules apply, and the extension's data stays hidden.
- The `_etag` of a core resource that the extension extends changes when the setting changes.
- Other extensions are not affected.
- CDC messages do not change. They still contain the extension's data.
- After the name is removed from the setting and DMS restarts, the stored data is returned again.

**Tests**

- Unit: the setting, with an empty value, a different case, an unknown name and the core project.
- Unit: the API root, the OpenAPI documents, the dependencies, the XSD list and files, and `token_info`.
- API integration on both engines:
    - Write a contact with Sample data. Exclude Sample, and read and update the contact. Remove the exclusion, and check that the Sample data did not change.
    - The same with a profile.
    - A client whose profile has a rule for the excluded extension can still read and update core resources, and does not get 406.
    - A resource of the excluded extension answers 404.
    - Deleting a core document that an extension resource uses answers 409.

**Documentation**

- `docs/CONFIGURATION.md` describes the setting.
- The operator guide describes how to stop offering an extension, and says that removing the package answers 503 and that CDC messages still contain the extension's data.
- FR-SCHEMA-5 in the PRD gets the exception in [PRD Change](./design.md#prd-change).

## Tasks

1. Add the setting and its validation.
2. Hide the extension's endpoints, and remove it from the API root, the OpenAPI documents, the dependencies, `/metadata/xsd` and `/oauth/token_info`.
3. Apply the exclusion to reads and writes of core resources, with the profile code.
4. Add the exclusion to the `_etag`.
5. Add the tests.
6. Update the documents.
