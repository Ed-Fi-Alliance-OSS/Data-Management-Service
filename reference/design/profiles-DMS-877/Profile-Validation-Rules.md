# Profile Validation Rules

## Overview

This document describes the validation rules and behavior for Ed-Fi API profiles in the Data Management Service (DMS).

## Validation Severity Levels

### Errors

Errors prevent profile loading entirely. Profiles with errors are not added to the profile cache and cannot be used for API filtering.

### Warnings

Warnings allow profile loading but log issues. Profiles with warnings are still usable for API filtering, but problems are noted in logs.

## Validation Rules by Profile Mode

### IncludeOnly Mode

IncludeOnly profiles specify exactly which data elements are allowed. All references must exist in the API schema.

#### Resource Validation

- **Rule**: Referenced resources must exist in the API schema
- **Severity**: Error
- **Example**: `<Resource name="School">` must match an existing resource

#### Property Validation

- **Rule**: Referenced properties must exist in the resource schema
- **Severity**: Error
- **Example**: `<Property name="schoolId">` must exist in the School resource

#### Extension Validation

- **Rule**: Referenced extensions must exist in the resource schema
- **Severity**: Error
- **Example**: `<Property name="extensionField">` in an extension must exist

#### Nested Object Validation

- **Rule**: Referenced nested object properties must exist
- **Severity**: Error
- **Example**: `<Property name="address.city">` must exist in the nested address object

#### Collection Validation

- **Rule**: Referenced collection properties must exist
- **Severity**: Error
- **Example**: `<Property name="students.studentId">` must exist in the students collection

#### Property Kind

- **Rule**: As in the ODS/API, a `Property` rule under an IncludeOnly rule, at the root or inside
  an object, a collection or an extension, must not name a collection, including an array of
  scalar items such as descriptor URIs, or an object that is not a reference object. A reference
  object, such as `schoolReference`, is told apart by its full JSON path among the reference paths
  of the resource's document references. Use a `Collection` or `Object` rule to include a
  collection or an embedded object. A rule inside an object, a collection or an extension that an
  ExcludeOnly rule lists is not checked: the ExcludeOnly rule excludes that member whole, and the
  ODS/API leaves it out before it reads the rules under it. Nor is a rule inside an `Object` or
  `Collection` rule that an earlier element for the same member displaces (see Member Kind),
  because only the first element for a member applies
- **Severity**: Error
- **Example**: `<Property name="gradeLevels"/>` in a School IncludeOnly rule, or
  `<Property name="contentStandard"/>` in a LearningStandard IncludeOnly rule, rejects the profile;
  `<Property name="localEducationAgencyReference"/>` is valid. Under a LearningStandard
  ExcludeOnly rule, `<Object name="contentStandard" memberSelection="IncludeOnly">` with
  `<Property name="authors"/>` is valid, because `contentStandard` is excluded. Under a
  LearningStandard IncludeAll rule, `<Object name="contentStandard" memberSelection="IncludeAll"/>`
  followed by `<Collection name="contentStandard" memberSelection="IncludeOnly">` with
  `<Property name="authors"/>` is valid, because the `Object` element applies

#### Collection Item Keys

- **Rule**: As in the ODS/API, an IncludeOnly rule inside a collection item, for the item itself
  or for an object in it, always includes the item's key members, the same compiled keys
  that Identity Member Exclusion checks below. A rule that leaves one out is valid, and the loaded
  profile adds it, so reads and writes keep it (see DMS-Profiles-Design.md, section 6.2.4)
- **Severity**: None
- **Example**: a `requiredAssessments` IncludeOnly rule that lists only
  `<Collection name="scores" memberSelection="IncludeAll"/>` also includes `assessmentReference`

### ExcludeOnly Mode

ExcludeOnly profiles specify which data elements are excluded. As in the ODS/API, a rule at any
level that names a member the resource does not have, or that excludes an identity member, makes
the profile invalid. The only tolerated missing reference is an IncludeAll extension rule; see
Extension Validation.

#### Resource Validation

- **Rule**: Referenced resources must exist in the API schema
- **Severity**: Error
- **Example**: `<Resource name="School">` must match an existing resource

#### Property, Object and Collection Validation

- **Rule**: Each `Property`, `Object` and `Collection` rule must name a member of the resource,
  at the root and inside objects, collections and extensions
- **Severity**: Error
- **Example**: `<Collection name="NoSuchCollection" memberSelection="IncludeAll"/>` rejects the
  profile, as does `<Property name="nonExistentCity"/>` inside an `address` object rule

#### Member Kind

- **Rule**: In every member selection mode, as in the ODS/API, an `Object` or `Collection` rule
  matches the member it names whatever the member's kind. Before validation, DMS moves each
  `Object` and `Collection` rule to the kind the schema declares (a collection, an object, or a
  property for a scalar), keeping its member selection and child rules, so the rules above apply
  to the member it names. When several `Object` or `Collection` elements at one level name the
  same member, the element that comes first in the XML applies, whichever kind each is, as in the
  ODS/API; the others are still validated against the member, for unknown members and excluded
  identity members, but not for Property Kind. The child rules of a rule that names a
  scalar select nothing, but a server-generated name among them is still an error. One exception
  keeps earlier write behavior. Under a write IncludeOnly rule, the loaded profile drops an
  `Object` rule that names an array of scalar items, such as descriptor URIs, so the write leaves
  the array out, because the relational backend stores only object items. Validation still checks
  that rule as a `Collection` rule. Use a `Property` rule for a scalar, descriptor or reference
  object such as `schoolReference` (see DMS-Profiles-Design.md, section 7.1). As in the ODS/API, a
  `Property` rule under an ExcludeOnly rule that names a collection, or an object that is not a
  reference object, excludes the whole member: the loaded profile holds an IncludeAll `Collection`
  or `Object` rule with no child rules for it, unless a `Collection` or `Object` rule names the
  member too. Validation checks the `Property` rule as written. Under IncludeOnly, such a
  `Property` rule is an error (see Property Kind).
- **Severity**: None
- **Example**: `<Collection name="webSite" memberSelection="IncludeAll"/>` lists the `webSite`
  scalar, `<Object name="gradeLevels" memberSelection="IncludeAll"/>` the `gradeLevels`
  collection, and, under ExcludeOnly, `<Property name="gradeLevels"/>` excludes the whole
  `gradeLevels` collection

#### Extension Validation

- **Rule**: An extension rule whose name is not an extension of the resource is an error when it
  is not IncludeAll, or when its parent is IncludeOnly. An IncludeAll extension rule that names no
  extension under an ExcludeOnly or IncludeAll parent logs a warning and is dropped, so the
  profile still loads. Inside an extension that exists, members follow the property, object and
  collection rules above.
- **Severity**: Error, or Warning for an IncludeAll rule naming a missing extension under an
  ExcludeOnly or IncludeAll parent
- **Example**: `<Extension name="Missing" memberSelection="IncludeAll"/>` logs a warning;
  `<Property name="nonExistentField"/>` inside an existing extension's ExcludeOnly rule rejects
  the profile

#### Identity Member Exclusion

- **Rule**: Identity members cannot be excluded. An ExcludeOnly rule excludes each property,
  object and collection it lists in full, so listing a reference or object that holds an identity
  member also excludes that identity member. As in the ODS/API, the key members of a collection
  item are identity members of the item: a rule inside the item cannot exclude them, while a rule
  that lists the whole collection can. The keys are the semantic identity bindings of each
  collection table in the deployment's compiled relational mapping set. That covers base and
  extension collections, and keeps the compiler's choices: a collection's own
  `arrayUniquenessConstraints` paths, including an extension's constraint that
  the compiler aligns onto a base collection, take precedence; an item with none is keyed by the
  identity of its one document reference, such as `classPeriodReference` on BellSchedule
  `classPeriods`. The merged API schema can lose an extension constraint whose relative paths
  match a base one, so the compiled keys are authoritative. The catalog resolves the mapping set
  once per build; if it cannot, the build fails as unavailable profile data (503). The next
  request that needs the catalog builds it again. A mapping set provider with a nonzero
  `MappingPacks:FailureCooldownSeconds` returns its cached mapping failure until the cooldown
  expires.
- **Severity**: Error
- **Example**: `<Property name="schoolId"/>` rejects a School profile,
  `<Object name="schoolReference"/>` rejects a StudentSchoolAssociation profile, and a
  `requiredAssessments` ExcludeOnly rule that lists `<Object name="assessmentReference"/>` rejects
  a GraduationPlan profile

### IncludeAll Mode

IncludeAll profiles keep every data element. Validation ignores the `Property` rules of an
IncludeAll rule, because they select nothing. It descends into each known object and collection,
so an IncludeOnly or ExcludeOnly rule nested beneath an IncludeAll rule follows the rules of its
own mode.

An `Object` or `Collection` rule that names a member the resource has goes through Member Kind
in both reads and writes: DMS moves it to the kind of that member, so a differently typed element
naming a known member is accepted. Reads and writes treat a rule that names a member the resource
does not have differently:

- **Write**: DMS builds a scope for every `Object` and `Collection` rule of a write content type,
  at any depth and whatever its parent's member selection, and each scope must resolve in the
  resource schema. Such a rule under an IncludeAll rule rejects the profile.
- **Read**: An IncludeAll rule keeps every member, so such a rule directly under a read IncludeAll
  rule, at the root or nested, selects nothing. DMS drops it when the profile loads, before
  validation, however many rules repeat the name, and the profile loads. Any unknown member under
  a read IncludeOnly or ExcludeOnly rule is still an error.

- **Rule**: `Object` and `Collection` rules must name a member the resource has (see Member
  Kind), except directly under a read IncludeAll rule, where a rule naming no member is dropped
- **Severity**: Error, or none for a rule dropped under a read IncludeAll rule
- **Example**: `<WriteContentType memberSelection="IncludeAll">` containing
  `<Collection name="NoSuchCollection" memberSelection="IncludeAll"/>` rejects the profile;
  the same rule in a `<ReadContentType memberSelection="IncludeAll">` is dropped, and the profile
  loads

## General Validation Rules

### Extension Wrapper

A `Property`, `Object` or `Collection` rule that names the `_ext` wrapper makes the profile
invalid with an Error, in every member selection mode and at any depth. Select an extension with
an `Extension` rule that names its namespace.

For example, `<Collection name="_ext" memberSelection="IncludeAll"/>` and
`<Object name="_ext" memberSelection="IncludeAll"/>` reject the profile.
`<Extension name="Sample" memberSelection="IncludeAll"/>` selects the Sample extension.

### Empty Profiles

- **Rule**: Profiles with no resource definitions are valid
- **Severity**: Valid (no issues)
- **Example**: `<Profile name="EmptyProfile"></Profile>` is allowed

### Multiple Resources

- **Rule**: All resources in a profile are validated independently
- **Severity**: Varies by individual resource validation results
- **Example**: A profile with 3 resources validates each resource separately

### Resource Binding

- **Rule**: Each `Resource` element is validated against the one resource it binds to: the resource
  of its `logicalSchema` project, the core resource when it has none, or else the one extension
  resource of its name (see DMS-Profiles-Design.md, 4.4). A `logicalSchema` that names no project
  of the API schema, a project without the resource, such as `Sample` for `School`, which Sample
  only extends, or an unqualified name that several extension projects define is an error.
- **Severity**: Error
- **Example**: `<Resource name="Contact" logicalSchema="Homograph">` is validated against the
  Homograph `Contact`, so it may name members only that resource has

### Content Types

- **Rule**: Both ReadContentType and WriteContentType are validated if present
- **Severity**: Varies by content type validation results
- **Example**: Read and write filtering rules are validated separately

### Case Sensitivity

- **Rule**: Profile and resource names are case-insensitive for lookup but preserved in definitions
- **Severity**: N/A (handled during profile resolution)
- **Example**: "school" matches "School" resource

## Implementation Details

### Validation Process

1. Profile definition is parsed from XML/JSON
2. Each resource in the profile is validated against the API schema
3. Validation failures are collected with appropriate severity levels
4. Profiles with errors are blocked from loading
5. Profiles with warnings are loaded but issues are logged

### Error Handling

- Validation errors prevent profile caching and usage
- Validation warnings allow profile usage but log issues
- All validation failures include detailed messages with profile, resource, and member context

### Logging

- A definition that fails to parse as XML is logged at Warning level, and the profile is rejected
- API-schema validation errors are logged at Error level with detailed failure information, and
  the profile is rejected
- Validation warnings are logged at Warning level with detailed failure information, and the
  profile loads
- Successful validations are logged at Debug level with summary statistics

## Examples

### Valid IncludeOnly Profile

```xml
<Profile name="SchoolBasic">
  <Resource name="School">
    <ReadContentType>
      <Property name="schoolId"/>
      <Property name="nameOfInstitution"/>
    </ReadContentType>
  </Resource>
</Profile>
```

### Invalid IncludeOnly Profile (Error)

```xml
<Profile name="SchoolInvalid">
  <Resource name="School">
    <ReadContentType>
      <Property name="nonExistentField"/>  <!-- Error: property doesn't exist -->
    </ReadContentType>
  </Resource>
</Profile>
```

### Invalid ExcludeOnly Profile (Error)

```xml
<Profile name="SchoolExclude">
  <Resource name="School">
    <ReadContentType memberSelection="ExcludeOnly">
      <Property name="schoolId"/>  <!-- Error: cannot exclude identity -->
      <Property name="nonExistentField"/>  <!-- Error: field doesn't exist -->
    </ReadContentType>
  </Resource>
</Profile>
```

### Valid ExcludeOnly Profile with Warning

```xml
<Profile name="SchoolExcludeWithWarning">
  <Resource name="School">
    <ReadContentType memberSelection="ExcludeOnly">
      <Property name="webSite"/>
      <Extension name="Missing" memberSelection="IncludeAll"/>  <!-- Warning: extension doesn't exist -->
    </ReadContentType>
  </Resource>
</Profile>
```

## Testing

Profile validation is tested through:

- Unit tests for individual validation rules
- Integration tests for profile loading behavior
- E2E tests for API filtering with validated profiles

See the test files in `src/dms/core/EdFi.DataManagementService.Core.Tests.Unit/Profile/` for detailed test coverage.
