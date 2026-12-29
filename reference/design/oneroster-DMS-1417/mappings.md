# Mapping definitions and compilation

[Design overview](README.md) · [Resource rules](resources.md) · [Storage and refresh](data-access.md)

## Ownership and packaging

Ship one reviewed, versioned JSON bundle as an embedded DMS resource per supported OneRoster
version. The **DMS team alone** maintains it. Deploy a mapping revision with a DMS release.
CMS holds neither executable expressions nor replacement mappings. An operator cannot upload
a file, change field precedence, override an identity rule or provide SQL. Descriptor values
in the store remain data inputs subject to the rules below.

The manifest identifies the format version, protocol version, bundle revision, exact supported
model versions, required operations and the definitions of sources, identities, translations
and projections. CI rejects undeclared files, duplicate names, unknown fields and references
to unregistered operations. Use typed `System.Text.Json` records. Keep the manifest separate
from ApiSchema. A rule change invalidates affected plans and projections while leaving
[RelationalMappingVersion](../../../docs/RELATIONAL-BACKEND.md#relationalmappingversion-release-cadence)
and the Ed-Fi schema hash alone.

## Authoring contract

| Section | What an author must supply |
| --- | --- |
| Source | Logical Ed-Fi resource name, scalar or collection path, expected type, cardinality, required or optional status, organization and applicable standard. |
| Edge | Starting alias, reference path, target alias and expected relationship. A reverse edge names its forward reference and declares collection handling. |
| Identity | A named, ordered list of typed inputs and formatting rules. Other projections reference the same identity definition. |
| Property | Output type, operation, inputs, requiredness and omission or conflict rule. Every input carries its source and property dependencies. |
| Collection | Element key, deduplication, ordering and any organization boundary. A single-valued output requires an explicit priority or reduction. |
| Visibility | Allowed ownership paths, required evidence, required and optional source branches, and dependencies for timestamps and references. DMS always enforces the effective source policy. |

For example, this fragment declares the main Class traversal. The production definition also
includes the Session edge, periods, timestamps and other fields in the [Class rules](resources.md#classes).

```json
{
  "name": "Class",
  "root": { "alias": "section", "resource": "Section" },
  "identity": "SectionKey",
  "edges": [
    { "from": "section", "path": "$.courseOfferingReference", "as": "offering", "resource": "CourseOffering", "required": true },
    { "from": "offering", "path": "$.courseReference", "as": "course", "resource": "Course", "required": true },
    { "from": "offering", "path": "$.schoolReference", "as": "school", "resource": "School", "required": true }
  ],
  "organization": "school",
  "properties": {
    "title": {
      "operation": "firstNonBlank",
      "inputs": [
        { "source": "offering", "path": "$.localCourseTitle", "optional": true },
        { "source": "course", "path": "$.courseTitle" }
      ],
      "required": true
    },
    "course": { "operation": "reference", "source": "course", "identity": "CourseKey", "required": true }
  }
}
```

Keep simple operations such as source, constant, identity, reference, first nonblank,
descriptor lookup and ordered distinct collection in the bundle. For a rule specific to one
resource, such as staff role selection or district year dates, name a typed C# operation
and declare its inputs in JSON. Implement the rule once in the shared compiler over
authorized inputs. It must produce a set-based plan for both engines. No expression
language or per-record database calls are needed. Review and test new operations with
their mappings, including all dependencies used for ranking and filtering.

Keep model variation in named sources. For example, the ethnicity rule returns
`(student, educationOrganization, nullable boolean, source stamp)`. Bind it to
`StudentEducationOrganizationAssociation.hispanicLatinoEthnicity` in 5.2 and
`StudentDemographic.hispanicLatinoEthnicity` in 6.1. Both use the student and organization
references. Bind 6.2 explicitly after model review. An unknown version never selects the
nearest definition.

## Binding and execution

1. **Resolve the installed model.** For each supported effective schema, read the merged
   ApiSchema including extensions. Verify resource, property, reference target, type,
   multiplicity and identity paths. An optional value may be absent on a record. An
   optional model branch may be absent only when the version explicitly allows it.
2. **Resolve storage.** Use the selected [MappingSet](../../../src/dms/backend/EdFi.DataManagementService.Backend.External/MappingSetContracts.cs)
   for physical tables, reference document keys, column bindings, collection linkage,
   presence conditions and root stamps. Follow the checks in
   [ReferenceIdentityQueryTargetResolver](../../../src/dms/backend/EdFi.DataManagementService.Backend.Plans/ReferenceIdentityQueryTargetResolver.cs).
   For example, the school component in a Section's offering reference can have multiple
   paths to a shared canonical column. Accept equivalent bindings only when their guards
   agree. Reject remaining ambiguity. Never reconstruct shortened physical names.
3. **Build a logical plan.** Resolve a finite graph of source facts and reference checks.
   Expand required identity, policy, descriptor and timestamp dependencies even for a
   narrow `fields` selection. Use keys for back-references such as organization children.
   Reject recursive value definitions. Collect each multi-valued input independently to
   avoid multiplying roles by addresses or class periods by other child collections.
4. **Compile extraction.** Emit a typed relational source for each fact set and authorization
   relation. Follow the provider checks in the [education organization compiler](../../../src/dms/backend/EdFi.DataManagementService.Backend.Plans/EducationOrganizationProjectionSqlCompiler.cs).
   Store only declared inputs, including candidate alternatives, subject and organization
   keys and necessary policy evidence. Never collapse competing organizations during extraction.
5. **Compile the read.** Resolve each relation against the selected publication.
   Restrict it by the [source policy](security.md) before using its contents.
   Use set-based joins, existence checks, partitioned ranking and aggregation. Both engines
   consume the same typed operations. Provider adapters handle quoting, parameters, date
   expressions, comparison keys and pagination. Build response envelopes from the page only.
   Reading the whole roster into application memory to filter it would defeat paging.

The Class title step filters both candidate sources for permission before testing for a
blank string. A profile that omits the local title lets the visible Course supply the
fallback. A hidden Course invalidates the required reference even when the local title exists.

### Descriptor handling

Use reviewed translation sets for terms, instructional calendar events, staff classification,
classroom position, sex and race. Key by source descriptor type, namespace, code and destination
vocabulary. Capture the visible descriptor and any permitted Ed-Fi `DescriptorMapping` inputs
with the publication. The bundle declares which source namespaces and destination values
are admissible. Store rows can supply data for those declared lookups only. Treat duplicate
identical results as one. Reject conflicting translations at the same declared priority.
Never seed or edit Ed-Fi descriptors in a roster read or refresh.

Resolve translation applicability after authorization. A missing required translation suppresses
the affected output and dependent references. Omit an optional value when it cannot be mapped.
Count gaps by mapping and reason for operators. A globally invalid bundle blocks activation.
An isolated bad input must not invalidate unrelated records for a different caller.

### Reuse and failure isolation

Cache immutable plans by effective schema hash, SQL dialect, relational mapping version,
mapping revision, operation, query shape and applicable policy and profile identities and
revisions. Bind client values at execution. Bound the cache, and keep target data, descriptor
values and credentials out of plans. Scope any data cache to tenant, logical store, target,
publication and revision. Avoid caller result caching initially.

Compile at startup for known models and before first activation on a newly assigned target.
Reject an incompatible mapping and its dependent operations with diagnostics naming the
definition, path, expected shape and model version. Keep other compatible projections and
ordinary Ed-Fi traffic available. A replacement deployment must prepare compatible data
before switching readers. See [upgrade handling](operations.md#upgrade-and-recovery).
