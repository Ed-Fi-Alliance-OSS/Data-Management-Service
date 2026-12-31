---
jira: not filed
source_spike: DMS-1699
points: 2 (suggested)
---

# Story: Assign Core Resource Key Ids First

## TL;DR

DMS gives every resource a number, and today an extension whose name sorts before `Ed-Fi` shifts the numbers of all core resources.
This change always numbers the core resources first, so adding an extension never changes them.

## Description

`ResourceKeyId` values are assigned by sorting project and resource names.
A project named `Alpha` sorts before `Ed-Fi` and moves all 474 core ids.
On an existing database, every document would then have to be rewritten.

This story changes the sort to `(isExtensionProject, ProjectName, ResourceName)`.
It goes first, so that `ddl extend` (story 02) knows only one id order.

**Standard databases are not affected.**
Both schema sets that the 8.1.1 upgrade utility accepts, and every published template, list `Ed-Fi` first, so their ids do not change.
A database with a project that sorts before `Ed-Fi`, such as `Alpha`, answers 503 after this change and must be created again. This is a breaking change.
An established CDC deployment with such a project cannot do that, so it must stay on its current release.

The design is in [design.md, Core Ids First](./design.md#core-ids-first-d9).

## Acceptance Criteria

**Order**

- `ResourceKeySeedProvider` sorts the core project first, then by project name and resource name, with ordinal comparison.
- It finds the core project with `isExtensionProject`, not by its name.
- Ids are still 1 to N, and the seed hash keeps its `v1` format.
- `RelationalMappingVersion` does not change.
- No golden file changes.

**Documentation**

- `ddl-generation.md:661` and `:669` have the new text from the design.
- `ddl-generation.md:623` and `:736`, and `data-model.md:45-46`, agree with it.
- The comments in `ResourceKeySeedProvider.cs` and `IResourceKeySeedProvider.cs` describe the new order.
- `docs/changelog/8.2.0.md` lists the change under "Breaking changes", and says which databases must be created again. It has the query from the design that finds an affected database before the upgrade, and says that an established CDC deployment has no supported upgrade for this change.

**Tests**

- Unit: the core comes first, also when an extension project sorts before it.
- Unit: the ids and the seed hash of a standard schema set (`Ed-Fi`, `Homograph`, `Sample`) are the same as before.
- Integration on both engines: a database with the core and an extension named `Alpha` is provisioned with the core ids first, and a second `ddl provision` accepts it.

## Tasks

1. Change the sort in `src/dms/core/EdFi.DataManagementService.Core/Startup/ResourceKeySeedProvider.cs:66-70`, and the comments there and in `IResourceKeySeedProvider.cs`.
2. Change the test helper that repeats the sort, `src/dms/backend/EdFi.DataManagementService.Backend.Plans.Tests.Unit/RuntimePlanFixtureModelSetBuilder.cs:453-456`.
3. Add the unit and integration tests.
4. Update `ddl-generation.md` and `data-model.md` in `reference/design/backend-redesign/design-docs/`, and the 8.2.0 changelog.
