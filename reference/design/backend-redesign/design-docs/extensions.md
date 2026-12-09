# Backend Redesign: Extensions (`_ext`) — Relational Mapping (Tables per Resource)

## Status

Draft.

This document is the extensions deep dive for `overview.md`.

- Overview: [overview.md](overview.md)
- Data model: [data-model.md](data-model.md)
- Flattening & reconstitution deep dive: [flattening-reconstitution.md](flattening-reconstitution.md)
- Transactions, concurrency, and cascades: [transactions-and-concurrency.md](transactions-and-concurrency.md)
- DDL Generation: [ddl-generation.md](ddl-generation.md)
- Strengths and risks: [strengths-risks.md](strengths-risks.md)

## Table of Contents

- [Scope](#scope)
- [Goals & Constraints](#goals--constraints)
- [Table naming patterns](#table-naming-patterns-borrowed-from-the-old-flattening-design)
- [Detecting extensions in ApiSchema](#detecting-extensions-in-apischema)
- [Relational mapping rules](#relational-mapping-rules)
- [Flattening integration](#flattening-postput-integration)
- [Reconstitution integration](#reconstitution-getquery-integration)
- [Example](#example-contact--sample-extension-resource--common-type)
- [Schema validation notes](#schema-validation-notes)

---

## Scope

Defines how Ed-Fi-style extensions (`_ext`) are represented in the relational primary store:

- resource extensions (`isResourceExtension: true`)
- extension fields under `_ext` at the resource root
- extension fields under `_ext` inside common types, including within collections and nested collections
- multiple extension projects (e.g., Sample + TPDM) simultaneously

Authorization is addressed separately in [auth.md](auth.md). Extension-specific notes:
- Extension-defined resources (e.g., `tpdm.Candidate`) participate in authorization the same way as core resources; MetaEd already identifies them and emits `securableElements` in their ApiSchema.
- Fields added to core resources via extensions do not become new `securableElements` and therefore cannot participate in authorization decisions (authorization remains based on the resource’s defined securable elements and configured strategies).

## Goals & Constraints

- **Schema-driven, no codegen**: derive extension tables/columns from effective `ApiSchema.json` (`jsonSchemaForInsert` + `documentPathsMapping`) and compile plans at startup.
- **Low coupling to document shape**: treat `_ext` as a generic “project-scoped subtree” discovered via JSON schema traversal (no hard-coded paths).
- **Cross-engine**: PostgreSQL + SQL Server parity.
- **No core-table widening**: avoid merging extension columns into core resource tables; keep extension projects’ data in their own table hierarchies.

## Table naming patterns (borrowed from the old flattening design)

Table naming patterns come from `reference/design/flattening-metadata-design.md`:
- extension root tables are named `{ResourceName}Extension`
- extension collection tables are named `{ResourceName}Extension{CollectionSuffix}` using PascalCase

This redesign keeps those table-name patterns, while using the redesigned key strategy (`DocumentId` for root scope and `CollectionItemId` for collection/common-type scopes).

### Physical database schemas

Each project (core and extension) has its own physical DB schema derived from `ProjectEndpointName` (the URL segment):

- core: `ed-fi` → `edfi`
- extension example: `sample` → `sample`, `tpdm` → `tpdm`

Extension tables for project `P` live in schema `P` (not in the core schema).

## Detecting extensions in ApiSchema

DMS already merges extension resource:schemas into the effective schema at runtime (see `ProvideApiSchemaMiddleware`). This design assumes the relational mapper consumes that merged/effective schema.

### `_ext` project key resolution

When the mapper finds a JSON schema object property named `_ext`, its child property names are treated as *extension-project keys*.

Resolve an `_ext` key `k` to a `ProjectEndpointName` as follows:

1. If `k` matches a configured `projectSchema.projectEndpointName` (case-insensitive), it is that `ProjectEndpointName`.
2. Else if `k` matches a configured `projectSchema.projectName` (case-insensitive), map it to that project’s `ProjectEndpointName` (defensive fallback).
3. Else fail fast (schema compilation/startup validation): unknown extension key.

This supports either `ProjectEndpointName` tokens (recommended) or MetaEd project name tokens inside `_ext`.

### Where `_ext` can appear

`_ext` can appear:

- at the resource root: `$._ext.{project}`
- inside common types: `$.addresses[*]._ext.{project}`, `$.addresses[*].periods[*]._ext.{project}`, etc.

The mapper discovers these sites by walking `jsonSchemaForInsert` and finding `_ext` at any depth.

Note: common-type extension attachment points must be represented explicitly in ApiSchema so core `jsonSchemaForInsert` includes `_ext` at those sites. Do not rely on OpenAPI fragments `openApiFragments.resources.exts` (schema patches) for relational mapping; see `reference/design/backend-redesign/epics/01-relational-model/09-common-extensions.md`.

## Relational mapping rules

### 1) Resource-level `_ext` → extension root table (1:1 per project)

For a base resource `R` and an extension project endpoint name `p` where `$._ext.{p}` exists:

- Create `{pSchema}.{R}Extension`
- Primary key: `DocumentId` (same surrogate key as the base resource row)
- FK: `DocumentId` → `{baseSchema}.{R}(DocumentId)` ON DELETE CASCADE
- Columns: scalar columns derived from the JSON schema under `$._ext.{p}`, plus FK columns for references/descriptors (using the same rules as core mapping)

**Row presence rule**
- If the document has no values under `$._ext.{p}` (absent or empty after Core pruning), do not store a row in `{R}Extension`.
- A profiled write can leave this row with only its key. See the profiled-write exception in the row presence rule of rule 2.

### 2) `_ext` inside common types and collections → extension scope tables aligned to stable base identities

When an `_ext.{p}` subtree appears inside a base table scope (root or a collection element), store it in a table keyed to the stable identity of the base scope it extends.

Example: core has `edfi.SchoolAddress` with internal key `CollectionItemId`. If `_ext.sample` exists under `$.addresses[*]`, create:

- `sample.SchoolExtensionAddress`
  - key column: `BaseCollectionItemId`
  - FK back to `edfi.SchoolAddress(CollectionItemId)` ON DELETE CASCADE
  - extension scalar/ref/descriptor columns from the schema under that `_ext.sample` site

This “key alignment” rule ensures:
- no orphan extension rows,
- correct delete cascades,
- deterministic reconstitution (extension rows attach to the correct base element by stable base identity).

**Row presence rule**
- If a collection/common-type `_ext.{p}` site has no values after Core pruning, do not store an aligned extension scope row.
- If that `_ext.{p}` site has any persisted values, including descendant extension child collections, materialize the aligned extension scope row so child tables have a stable immediate parent anchor.
- Profiled writes make an exception for an extension site keyed by the document's `DocumentId`, at `$._ext.{p}` (rule 1) or inside an object inlined into the root row, such as `$.box._ext.{p}`, and for a site attached directly to a collection item and keyed by `BaseCollectionItemId`, such as `$.addresses[*]._ext.{p}`. The separate-table merge makes the same decision for both keys.
  - A writable-profile request that supplies the extension scope and removes the last item of its child collection updates the existing row. When no other extension content survives the merge, the row keeps only its key.
  - Reconstitution omits an empty extension, so the stored document leaves it out. A profile that exposes the scope reports it `VisibleAbsent`, and a profile that hides the scope still reports it `Hidden`.
  - A later profiled write that supplies the scope again must pass the profile's create check (`Creatable`), as a new scope would. It then reuses the existing row instead of inserting a second row with the same key.
  - For a site inside an object on the root row, a key-only row with no surviving child rows has no content, so it does not keep that object in the stored document (see the non-collection scope outcome table in [profiles.md](profiles.md#exhaustive-non-collection-scope-outcome-table)). The rule that keeps the required members of an omitted enclosing object applies only to objects on the root row.

### 3) Arrays under `_ext` → extension child tables (`CollectionItemId` + root document scope + parent-scope keys)

Arrays inside an extension subtree create extension child tables using the same `CollectionItemId` + root document scope + parent-scope strategy as core collections.

Naming follows the old pattern:
- `{R}Extension{Suffix}` (or nested suffix) using PascalCase base names derived from the array property path.

See [Example](#example-contact--sample-extension-resource--common-type) for explicit root-level and collection-aligned extension child-table key shapes.

### 3a) Foreign-key chains and delete semantics for extension child tables

- Root-level extension child collections reuse `<Root>_DocumentId` as both:
  - the root locator for hydration/reconstitution and plan addressing, and
  - the immediate parent key for the root-level extension row `{ProjectSchema}.{Resource}Extension(DocumentId)`.
- For root-level extension child collections, delete propagation follows the extension-parent chain:
  - base root delete cascades to `{ProjectSchema}.{Resource}Extension`,
  - `{ProjectSchema}.{Resource}Extension` delete cascades to the root-level extension child rows through that same `<Root>_DocumentId` column.
- Because the extension-parent chain already reaches the child rows, the child table does not need a second independent cascading FK directly to the base root table merely to restate root scope. The column still serves as the root locator, but delete propagation stays on the immediate-parent chain to avoid redundant cascade paths.
- Collection-aligned extension child collections store `<Root>_DocumentId` plus `BaseCollectionItemId`. Their immediate parent is the aligned extension scope row keyed by `BaseCollectionItemId`, and that aligned extension scope row is itself anchored to the owning base collection/common-type row.
- Delete propagation for collection-aligned extension child collections therefore runs:
  - base collection/common-type row delete cascades to the aligned extension scope row,
  - aligned extension scope row delete cascades to the aligned extension child collection rows.
- Nested extension child collections use the same pattern as core nested collections:
  - store `CollectionItemId`, `<Root>_DocumentId`, `ParentCollectionItemId`, and `Ordinal`,
  - attach to the immediate parent extension child row through `(ParentCollectionItemId, <Root>_DocumentId)`,
  - cascade deletes from the immediate parent extension child row rather than from a separate direct root FK.
- In all cases, the root `<Root>_DocumentId` column remains part of the physical row shape for addressing, batching, and deterministic reconstitution, while delete semantics follow the immediate parent chain.

### 4) References and descriptors inside extensions

Extension fields may include:
- document references (reference objects), and
- descriptor references (URI strings)

The mapping for references/descriptors inside `_ext` is identical to core:

- document references become `bigint ..._DocumentId` FK columns, resolved through the batched natural-key resolver.
- descriptor references become `int ..._DescriptorId` FK columns to `dms.Descriptor(DescriptorId)`.
  The same natural-key command returns the independent `int DescriptorId` and owning `bigint DocumentId`;
  extension writes, filters, collection matching, and copied descriptor identity parts bind the compact key.
  Hydration joins that key to `dms.Descriptor.DescriptorId` and reconstructs the original-case
  `Namespace + '#' + CodeValue`. Resolution carries the raw validated whole URI and folds case in
  SQL, without splitting it or trimming its components.

Root/parent document locators, metadata, locks, cache work, and authorization-view membership
retain `DocumentId`. Extension collection keys retain `bigint CollectionItemId`. Descriptor history
captures namespace/code values through the compact join; reading those snapshots after deletion
does not require a live descriptor.

`documentPathsMapping` remains the authoritative source for “this is a reference/descriptor” and for identity mapping.

## Flattening (POST/PUT) integration

During write materialization, extension row buffers are produced alongside core row buffers:

1. Traverse the JSON once (as in the core flattener).
2. Whenever an `_ext.{p}` subtree is encountered at a table scope, materialize the corresponding extension row for that scope.
3. Apply the same merge strategy as the core collection writer:
   - matched extension-scope rows keep their stable base identity and overlay visible request/resolved values onto stored row values using compiled bindings plus `HiddenMemberPaths`,
   - new extension child rows receive new `CollectionItemId`s,
   - omitted visible extension child rows are deleted,
   - hidden profile-scoped extension rows and hidden extension columns on matched rows are preserved.

This keeps extension semantics aligned with the core collection merge rules and avoids exposing per-element IDs in the API surface.

## Reconstitution (GET/query) integration

Reconstitution assembles the base JSON as usual, then overlays extensions:

1. Hydrate core root + child tables.
2. For each extension project schema `p` present in the effective schema, hydrate its extension tables for the page keyset.
3. During JSON writing:
   - emit `_ext` at the root (and/or within elements) only when there is at least one extension value to output
   - write values under `_ext.{p}` exactly as the schema defines (no flattening into the core object)

## Example: Contact + Sample extension (resource + common-type)

Assume:
- base project endpoint name: `ed-fi` → schema `edfi`
- extension project endpoint name: `sample` → schema `sample`
- base resource: `Contact`
- base collection: `addresses[*]`
- root-level extension child collection: `$._ext.sample.interventions[*]`
- collection-aligned extension child collection: `$.addresses[*]._ext.sample.services[*]`

Core tables:
- `edfi.Contact`
- `edfi.ContactAddress`

Sample extension tables:
- `sample.ContactExtension` (resource-level extension fields under `$._ext.sample`)
- `sample.ContactExtensionAddress` (extension fields under `$.addresses[*]._ext.sample`)
- `sample.ContactExtensionIntervention` (root-level extension child collection under `$._ext.sample.interventions[*]`)
- `sample.ContactExtensionAddressService` (collection-aligned extension child collection under `$.addresses[*]._ext.sample.services[*]`)

Required keys for the extension child tables:

1. Root-level extension child collection: `sample.ContactExtensionIntervention`
   - `CollectionItemId`: stable child-row identity
   - `Contact_DocumentId`: required root-scope key for the `Contact` document
   - immediate parent-scope key: `Contact_DocumentId` again, because the parent scope is the root-level extension row `sample.ContactExtension(DocumentId)`
   - `Ordinal`: sibling order within `$._ext.sample.interventions[*]`
   - FK/delete chain:
     - `Contact_DocumentId` points to `sample.ContactExtension(DocumentId)` as the immediate parent and uses `ON DELETE CASCADE`
     - deleting `edfi.Contact(DocumentId)` cascades to `sample.ContactExtension(DocumentId)`, which then cascades to `sample.ContactExtensionIntervention`
     - no second independent cascading FK to `edfi.Contact(DocumentId)` is required on the child table; `Contact_DocumentId` still serves as the root locator for plan/address purposes

2. Collection-aligned extension child collection: `sample.ContactExtensionAddressService`
   - `CollectionItemId`: stable child-row identity
   - `Contact_DocumentId`: required root-scope key for the `Contact` document
   - `BaseCollectionItemId`: required immediate parent-scope key, aligned to the stable base address row identity for `$.addresses[*]`
   - `Ordinal`: sibling order within `$.addresses[*]._ext.sample.services[*]`
   - FK/delete chain:
     - `BaseCollectionItemId` points to `sample.ContactExtensionAddress(BaseCollectionItemId)` as the immediate parent scope
     - `sample.ContactExtensionAddress(BaseCollectionItemId)` is itself aligned to `edfi.ContactAddress(CollectionItemId)`, so deleting the base address row cascades through the aligned extension scope to `sample.ContactExtensionAddressService`
     - `Contact_DocumentId` remains on the child table as the root locator for hydration, addressing, and deterministic ordering, but delete propagation still follows the immediate parent chain

In both cases, references and descriptors inside the extension child rows follow the same `..._DocumentId` / `..._DescriptorId` rules as core rows. If an extension child collection nests another extension child collection, the nested table keeps the root `Contact_DocumentId`, gets its own `CollectionItemId`, and uses `(ParentCollectionItemId, Contact_DocumentId)` to align to the immediate parent extension child row and cascade deletes through that parent-child chain.
