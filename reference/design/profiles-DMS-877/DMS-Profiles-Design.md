# DMS Profile Application Design Document

## DMS-877: Profile Enforcement in Data Management Service

### Overview

This document describes how the Data Management Service (DMS) applies API
Profiles during read and write operations. Profiles constrain the data surface
area of API Resources based on rules defined in XML profile definitions.

### Scope and Limitations

**Version 1 Limitation:** This implementation does not support multiple data
standards in multi-instance deployments. All instances within a deployment
must use the same data standard version.

---

## 1. Problem Statement

When an API client makes a request to DMS, the system must:

1. Determine if a profile applies (via header or assignment)
2. Validate the client is authorized to use the requested profile
3. For **reads**: Filter response to only include allowed fields
4. For **writes**: Validate that the operation respects profile constraints

---

## 2. Profile Header Format

### 2.1 Header Specification

Profiles are specified via Content-Type/Accept headers using this format:

```text
application/vnd.ed-fi.[resource-name].[profile-name].[usage-type]+json
```

| Component | Description | Example |
|-----------|-------------|---------|
| `resource-name` | Singular resource name (not the plural endpoint) | `student`, `school` |
| `profile-name` | Profile name (case-insensitive) | `student-exclude-birthdate` |
| `usage-type` | `readable` (GET), `writable` (POST/PUT) | `readable` |

**Important:** Resource name matching is **case-insensitive**. The resource name
in the header (e.g., `student`) is compared against the singular resource model
name (e.g., `Student`), not the plural endpoint path (e.g., `/students`).

### 2.2 Header Usage by Operation

| Operation | Header | Usage Type |
|-----------|--------|------------|
| GET | `Accept` | `readable` |
| POST | `Content-Type` | `writable` |
| PUT | `Content-Type` | `writable` |
| DELETE | N/A | N/A |

**Example Header Values:**

```text
GET:      Accept: application/vnd.ed-fi.student.exclude-birthdate.readable+json
POST/PUT: Content-Type: application/vnd.ed-fi.student.exclude-birthdate.writable+json
```

Note: Profiles do not apply to DELETE operations.

A GET's `Accept` header can list several media types, in one comma-separated
field or in repeated `Accept` fields. DMS searches the fields in order, and the
entries of each field in order, and selects the first entry that names an Ed-Fi
profile (a media type that starts with `application/vnd.ed-fi.`), skipping an
entry whose quality is zero (`q=0`). Other quality values do not change the
order. For example, the following header selects `exclude-birthdate`, because
standard JSON listed first does not bypass a profile listed after it.

```text
Accept: application/json, application/vnd.ed-fi.student.exclude-birthdate.readable+json
```

Only the selected entry is checked, so a selected entry that does not match the
profile format `application/vnd.ed-fi.{resource}.{profile}.{readable|writable}+json`
answers 400 (section 8.4), and a profile listed after it, or only with `q=0`, is
ignored. Only the media type is checked against that format. In an `Accept`
header DMS ignores the parameters after a `;`, so a valid profile media type
with malformed parameters is accepted.
When no entry is selected, the GET proceeds as if it named no profile, and the
client's assignments decide which profile applies (section 2.3). ODS/API 7.3.2
instead checks only the start of each raw `Accept` field, so it skips a field
that begins with `application/json`. A POST or PUT names its profile in its
`Content-Type` header instead.

### 2.3 Implicit Profile Application

When a client's application has exactly **one** profile assigned that covers
the requested resource:

- The profile is applied automatically
- Client can use standard `application/json` content type
- Client can also explicitly specify the profile (header takes precedence)

When a client's application has **no** profiles assigned:

- No implicit profile selection or assignment enforcement is applied
- Requests without a profile header proceed with the full resource
- If a profile header is provided, it is honored after normal header validation

When a client's application has **multiple** profiles covering the resource:

- Client **must** specify which profile to use via header
- Request without profile header returns an error
  
**Note:** If the application has one or more profiles but none apply to the
requested resource/verb, assignment enforcement is skipped; the request proceeds
without forcing or blocking a profile choice.

---

## 3. High-Level Request Flow

```text
Request ──> JWT Auth ──> Profile Resolution Middleware
                                     │
                         ┌───────────┴───────────┐
                         │ Profile in header?    │
                         └───────────┬───────────┘
                                Yes  │  No
                         ┌───────────┴───────────┐
                         │                       │
                         ▼                       ▼
                  ┌─────────────┐    ┌───────────────────────┐
                  │Parse header │    │Count assigned profiles│
                  └──────┬──────┘    └───────────┬───────────┘
                         │                       │
                         │           ┌───────────┼───────────┐
                         │           │           │           │
                         │          0            1          2+
                         │           │           │           │
                         │           │      Auto-select   Error
                         │           │       profile      403
                         │           │           │
                         └─────────┬─┴───────────┘
                                   │
                         ┌─────────┴─────────┐
                         │ Profile selected? │
                         └─────────┬─────────┘
                              Yes  │  No
                         ┌─────────┴─────────┐
                         │                   │
                         ▼                   │
                  ┌─────────────┐            │
                  │ Authorized? │            │
                  └──────┬──────┘            │
                    Yes  │  No               │
                    ┌────┴────┐              │
                    ▼         ▼              │
                 Store     Error             │
                 context    403              │
                    │                        │
                    └──────────┬─────────────┘
                               │
                               ▼
                    Continue to Read/Write Pipeline
```

---

## 4. Profile Resolution Middleware

### 4.1 Position in Pipeline

The Profile Resolution Middleware should be inserted **after** authentication
and **before** document validation:

```text
Existing Pipeline:
  1. RequestResponseLoggingMiddleware
  2. CoreExceptionLoggingMiddleware
  3. TenantValidationMiddleware
  4. JwtAuthenticationMiddleware
  5. ResolveDataStoreMiddleware
  6. ApiSchemaValidationMiddleware
  7. ProvideApiSchemaMiddleware
  8. ParsePathMiddleware
  9. ParseBodyMiddleware (for writes)
  ...

With Profile Support:
  1. RequestResponseLoggingMiddleware
  2. CoreExceptionLoggingMiddleware
  3. TenantValidationMiddleware
  4. JwtAuthenticationMiddleware
  5. ResolveDataStoreMiddleware
  6. ApiSchemaValidationMiddleware
  7. ProvideApiSchemaMiddleware
  8. ParsePathMiddleware
  9. >>> ProfileResolutionMiddleware <<<  (NEW)
  10. ParseBodyMiddleware (for writes)
  ...
```

### 4.2 ProfileResolutionMiddleware Responsibilities

1. **Parse profile header** (if present)
   - Extract resource name, profile name, usage type from header
   - Validate header format

2. **Validate usage type matches operation**
   - GET must use `readable`
   - POST/PUT must use `writable`

3. **Resolve profile definition**
   - Fetch from cache or CMS
   - Validate profile covers the requested resource, the one the endpoint's
     project and resource name identify (4.4)

4. **Validate authorization**
   - Check if client's application has the profile assigned
   - Handle implicit profile selection
   - Enforcement: compare chosen (or implicit) profile to the caller's allowed
  profiles for the target resource/verb; auto-apply when exactly one applicable
  profile exists; block with 403 if the chosen profile is not assigned or
  selection is ambiguous
   - If the application has no assigned profiles, skip assignment enforcement
   - If the application has assigned profiles but none apply to the requested
  resource/verb, skip assignment enforcement (do not block on an unassigned
  header in this edge case)

5. **Store in RequestInfo**
   - Add `ProfileContext` to `RequestInfo` for downstream use
   - Header parsing is evaluated per-request and is not cached

### 4.3 ProfileContext Data Structure

```csharp
public record ProfileContext(
    string ProfileName,
    ProfileContentType ContentType,  // Read or Write
    ProfileDefinition Definition,
    bool WasExplicitlySpecified
);

public record ProfileDefinition(
    string ProfileName,
    IReadOnlyList<ResourceProfile> Resources
);

public record ResourceProfile(
    string ResourceName,
    string? LogicalSchema,                    // Project the element names, or null (4.4)
    ContentTypeDefinition? ReadContentType,
    ContentTypeDefinition? WriteContentType
)
{
    public ProfileResourceProject? Project { get; init; } // Bound resource's project, set at catalog load
}

public record ProfileResourceProject(
    string ProjectName,                       // Canonical project name, e.g. "Ed-Fi", "Homograph"
    string ProjectEndpointName                // Endpoint path segment, e.g. "ed-fi", "homograph"
);

public record ContentTypeDefinition(
    MemberSelection MemberSelection,
    IReadOnlyList<PropertyRule> Properties,
    IReadOnlyList<ObjectRule> Objects,
    IReadOnlyList<CollectionRule> Collections,
    IReadOnlyList<ExtensionRule> Extensions
);

// Note: ExcludeAll is defined in the XSD but throws NotImplementedException in ODS/API.
// DMS should NOT support ExcludeAll to maintain compatibility.
public enum MemberSelection { IncludeOnly, ExcludeOnly, IncludeAll }

public record PropertyRule(string Name);

public record ObjectRule(
    string Name,
    MemberSelection MemberSelection,
    string? LogicalSchema,                        // Optional schema for extension objects
    IReadOnlyList<PropertyRule>? Properties,
    IReadOnlyList<ObjectRule>? NestedObjects,
    IReadOnlyList<CollectionRule>? Collections,
    IReadOnlyList<ExtensionRule>? Extensions      // Extensions can appear in nested objects
);

public record ExtensionRule(
    string Name,
    MemberSelection MemberSelection,
    string? LogicalSchema,                    // Optional schema for extension definitions
    IReadOnlyList<PropertyRule>? Properties,
    IReadOnlyList<ObjectRule>? Objects,
    IReadOnlyList<CollectionRule>? Collections
);

public record CollectionRule(
    string Name,
    MemberSelection MemberSelection,
    string? LogicalSchema,                            // Optional schema (inherited from ClassDefinition)
    IReadOnlyList<PropertyRule>? Properties,
    IReadOnlyList<ObjectRule>? NestedObjects,         // Collections can contain nested objects
    IReadOnlyList<CollectionRule>? NestedCollections, // Collections can contain nested collections
    IReadOnlyList<ExtensionRule>? Extensions,         // Collections can contain extensions
    CollectionItemFilter? ItemFilter                  // Single filter per collection (XSD maxOccurs="1")
);

public record CollectionItemFilter(
    string PropertyName,           // e.g., "AddressTypeDescriptor"
    FilterMode FilterMode,         // IncludeOnly or ExcludeOnly
    IReadOnlyList<string> Values   // Full descriptor URIs
);

public enum FilterMode { IncludeOnly, ExcludeOnly }
```

### 4.4 Resource Binding

When DMS loads the profile catalog, it binds each `<Resource>` element to one
resource of the API schema:

- A `logicalSchema` attribute names the resource's project by its project name,
  compared ignoring case, such as `logicalSchema="Sample"`, as in the ODS/API
  (`ProfileResourceModel`). The element binds to the resource of that name in
  that project. A project the API schema does not have, or a project without
  the resource, such as `logicalSchema="Sample"` on `School`, which Sample only
  extends, makes the profile invalid.
- An element without `logicalSchema` names the core resource, as the ODS/API
  defaults an omitted `logicalSchema` to Ed-Fi.
- When the core project has no resource of that name, DMS also binds an
  unqualified element to the one extension project that has one. When several
  extension projects have one, the name is ambiguous, and the profile is invalid
  until the element gives the `logicalSchema` of the resource it names.

A resource extension, such as the Sample fragment of the core School, is part
of the resource it extends, so an element never binds to it.

Every use of a loaded profile goes through that one binding. Validation checks
an element's rules against the bound resource's schema, and the catalog
completes them, such as adding collection item keys (6.2.4), from that
resource's compiled mapping. The catalog then records the bound resource's
project in `ResourceProfile.Project`, and the rules apply only on that
resource's endpoints. Profile selection, explicit or implicit, and the list of
available profile content types match the endpoint's project and resource name,
so a profile can give same-named resources of different projects, such as the
core `Contact` and a Homograph `Contact`, rules of their own. Profile OpenAPI
matches each path's project segment to `ProjectEndpointName` in the same way.
The profile content type names the resource only (2.1), as in the ODS/API; the
endpoint supplies the project.

---

## 5. Read Path (GET Operations)

### 5.1 Response Filtering Flow

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                         GET Request Processing                              │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  ┌─────────────────┐                                                        │
│  │  GetByIdHandler │                                                        │
│  │  or             │                                                        │
│  │  GetByQueryHandler                                                       │
│  └────────┬────────┘                                                        │
│           │                                                                 │
│           ▼                                                                 │
│  ┌─────────────────────────────────────────┐                                │
│  │  Fetch document(s) from repository      │                                │
│  └────────┬────────────────────────────────┘                                │
│           │                                                                 │
│           ▼                                                                 │
│  ┌─────────────────────────────────────────┐                                │
│  │  Is ProfileContext present in           │                                │
│  │  RequestInfo?                           │                                │
│  └────────┬────────────────────────────────┘                                │
│           │                    │                                            │
│          Yes                   No                                           │
│           │                    │                                            │
│           ▼                    ▼                                            │
│  ┌─────────────────┐  ┌─────────────────┐                                   │
│  │ Apply Profile   │  │ Return full     │                                   │
│  │ Filter          │  │ document        │                                   │
│  └────────┬────────┘  └────────┬────────┘                                   │
│           │                    │                                            │
│           ▼                    │                                            │
│  ┌─────────────────────────────┴──────────┐                                 │
│  │  ProfileResponseFilter.Filter()        │                                 │
│  │                                        │                                 │
│  │  For each property in document:        │                                 │
│  │    if MemberSelection == IncludeOnly:  │                                 │
│  │      keep only if in profile list      │                                 │
│  │    if MemberSelection == ExcludeOnly:  │                                 │
│  │      remove if in profile list         │                                 │
│  │                                        │                                 │
│  │  For each collection the profile lists:│                                 │
│  │    if parent is ExcludeOnly:           │                                 │
│  │      remove the whole collection       │                                 │
│  │    otherwise:                          │                                 │
│  │      apply collection-level rules      │                                 │
│  │      apply item-level filters          │                                 │
│  └────────┬───────────────────────────────┘                                 │
│           │                                                                 │
│           ▼                                                                 │
│  ┌─────────────────────────────────────────┐                                │
│  │  Return filtered response               │                                │
│  └─────────────────────────────────────────┘                                │
│                                                                             │
└─────────────────────────────────────────────────────────────────────────────┘
```

### 5.2 ProfileResponseFilter Implementation Approach

The filter operates on the JSON document after retrieval:

```csharp
public static class ProfileResponseFilter
{
    public static JsonNode Filter(JsonNode document, ResourceProfile profile)
    {
        var readContent = profile.ReadContentType;
        if (readContent == null) return document;

        var result = document.DeepClone();

        // Filter top-level properties
        FilterProperties(result, readContent.Properties, readContent.MemberSelection);

        // Filter collections. The parent's mode decides whether a listed collection is
        // visible (7.2): under ExcludeOnly it is excluded in full, so its own rule never applies.
        foreach (var collectionRule in readContent.Collections)
        {
            if (readContent.MemberSelection == MemberSelection.ExcludeOnly)
            {
                result.AsObject().Remove(collectionRule.Name);
            }
            else
            {
                FilterCollection(result, collectionRule);
            }
        }

        return result;
    }

    private static void FilterProperties(
        JsonNode node,
        IReadOnlyList<PropertyRule> rules,
        MemberSelection selection)
    {
        // Implementation varies by MemberSelection:
        // - IncludeOnly: Remove all properties NOT in rules list (except identity fields)
        // - ExcludeOnly: Remove all properties IN rules list
    }
}
```

### 5.3 Response Content-Type Header

When a profile is active (either explicitly specified or implicitly selected),
the response `Content-Type` header **must** be set to the profile-specific
media type. This is required for ODS/API compatibility.

**Format:**

```text
Content-Type: application/vnd.ed-fi.{resourceName}.{profileName}.readable+json
```

**Example:**

```text
Content-Type: application/vnd.ed-fi.student.student-minimum-data.readable+json
```

**Implementation:**

```csharp
private string GetReadContentType(ProfileContext? profileContext, string resourceName)
{
    if (profileContext == null)
    {
        return "application/json";
    }

    return $"application/vnd.ed-fi.{resourceName.ToLower()}.{profileContext.ProfileName.ToLower()}.readable+json";
}
```

**Rationale:** Setting the response Content-Type allows clients to:

1. Confirm which profile was applied (important for implicit selection)
2. Verify the profile matches their expectations
3. Handle profile-specific response parsing if needed

**ODS/API Reference:** `DataManagementControllerBase.GetReadContentType()` and
`ProfilesContentTypeHelper.CreateContentType()` implement this behavior.

### 5.4 Identity Field Protection

Certain fields are **always included** regardless of profile rules:

- Primary key fields (e.g., `id`)
- Identity fields that form the natural key (e.g., `studentUniqueId`)
- Reference fields that are part of the identity
- The key fields of each collection item under an `IncludeOnly` collection rule
  (6.2.4)

This prevents profiles from creating unusable responses.

---

## 6. Write Path (POST/PUT Operations)

### 6.1 Write Validation Flow

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                       POST/PUT Request Processing                           │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  ┌─────────────────────────────────────────┐                                │
│  │  ParseBodyMiddleware                    │                                │
│  │  (parse JSON body)                      │                                │
│  └────────┬────────────────────────────────┘                                │
│           │                                                                 │
│           ▼                                                                 │
│  ┌─────────────────────────────────────────┐                                │
│  │  ValidateDocumentMiddleware             │                                │
│  │  (removes members a writable profile    │                                │
│  │   excludes in full, then runs           │                                │
│  │   JSON schema validation)               │                                │
│  │  (existing overpost removal)            │                                │
│  └────────┬────────────────────────────────┘                                │
│           │                                                                 │
│           ▼                                                                 │
│  ┌─────────────────────────────────────────┐                                │
│  │  >>> ProfileWriteValidationMiddleware <<< (NEW)                          │
│  │                                        │                                 │
│  │  Is ProfileContext present?            │                                 │
│  └────────┬────────────────────────────────┘                                │
│           │                    │                                            │
│          Yes                   No                                           │
│           │                    │                                            │
│           ▼                    ▼                                            │
│  ┌─────────────────┐  ┌─────────────────┐                                   │
│  │ Validate write  │  │ Continue        │                                   │
│  │ constraints     │  │ pipeline        │                                   │
│  └────────┬────────┘  └────────┬────────┘                                   │
│           │                    │                                            │
│           ▼                    │                                            │
│  ┌─────────────────────────────┴──────────┐                                 │
│  │  For IncludeOnly profiles:             │                                 │
│  │    - Strip fields not in profile       │                                 │
│  │    (similar to overpost removal)       │                                 │
│  │                                        │                                 │
│  │  For ExcludeOnly profiles:             │                                 │
│  │    - Strip excluded fields             │                                 │
│  │                                        │                                 │
│  │  Note: Full body is accepted, profile  │                                 │
│  │  filtering happens at operation level  │                                 │
│  └────────┬───────────────────────────────┘                                 │
│           │                                                                 │
│           ▼                                                                 │
│  ┌─────────────────────────────────────────┐                                │
│  │  Continue to UpsertHandler              │                                │
│  └─────────────────────────────────────────┘                                │
│                                                                             │
└─────────────────────────────────────────────────────────────────────────────┘
```

### 6.2 Write Behavior

#### 6.2.1 Creatability Validation (POST)

Before a resource can be created, DMS must validate that the profile does not
exclude any **required** members. A resource is **not creatable** if the
profile's WriteContentType excludes:

- Any required (non-nullable) properties
- Any required references
- Any required collections (or required members within collection items)
- Any required embedded objects (or required members within embedded objects)

A collection or embedded object listed in an `ExcludeOnly` rule counts as
excluded, whatever the `memberSelection` of its own element (7.2, 7.4). A listed
extension does not make the resource non-creatable (7.5).

As in the ODS/API, an `<Object>` or `<Collection>` element matches the member it
names whatever the member's kind. When the profile loads, DMS moves each such
rule to the kind the schema declares: an element that names a collection becomes
a collection rule and one that names an object an object rule, each keeping its
`memberSelection` and child elements, and one that names a scalar becomes a
`<Property>` rule. So `<Object name="gradeLevels">` under `ExcludeOnly` excludes
the `gradeLevels` collection, and under `IncludeOnly` includes it with the
element's own rule. As in the ODS/API, a `<Property>` element that names a
collection, or an object that is not a reference, excludes the whole member
under `ExcludeOnly`: DMS loads it as an `IncludeAll` collection or object rule
with no child elements, unless an `<Object>` or `<Collection>` element names the
member too, in which case that element applies. So `<Property name="gradeLevels"/>`
under `ExcludeOnly` excludes the `gradeLevels` collection as a `<Collection>`
element would. Under `IncludeOnly`, such a `<Property>` element makes the
profile invalid, and a request that names the profile answers 406 (see
Profile-Validation-Rules.md), unless it is inside a member that an
`ExcludeOnly` rule lists, which is excluded whole (see 7.1), or inside an
element that an earlier element for the same member displaces, as described
below. DMS tells a reference object from an embedded
object by its full JSON path, at the root or inside an object, a collection item
or an extension, among the reference paths of the resource's document
references. One exception keeps the write behavior DMS had before rules
were moved by kind: under a write `IncludeOnly` rule, an `<Object>` element that
names an array of scalar items, such as descriptor URIs, is dropped, so the
write leaves the array out. The relational backend stores only object items.
Validation still checks the element as a collection rule, and reads and the
other write rules move it as usual. A collection item filter on an element that
names an object or scalar is dropped. When several `<Object>` or `<Collection>`
elements at one level name the same member, at any depth, the element that comes
first in the XML applies, whichever kind each is, as the ODS/API takes the first
element that names a member. The others are still validated against the member,
so an unknown member or an excluded identity member in one rejects the profile.
Because they never apply, a `<Property>` element at any depth inside one may name
a collection, or an object that is not a reference, even under `IncludeOnly`. For
example, a LearningStandard `IncludeAll` rule may hold `<Object
name="contentStandard" memberSelection="IncludeAll"/>` followed by an
`IncludeOnly` `<Object name="contentStandard">` or
`<Collection name="contentStandard">` element that lists
`<Property name="authors"/>`: the first element applies. In the other order, the
`IncludeOnly` element applies and rejects the profile. The child elements of an
element that names a scalar select nothing, but a server-generated name among
them still rejects the profile.

Request validation neither requires nor validates a collection, object or
extension that an `ExcludeOnly` rule lists. A request may omit such a member
even when the resource requires it, or send a value that would fail validation;
the write ignores it either way. As in the ODS/API, request validation also does
not require a scalar, such as a descriptor, that the profile hides at a visible
scope: a `<Property>` rule of an `ExcludeOnly` rule lists it, or an
`IncludeOnly` rule leaves it out. The same holds for a required scalar inside an
object or a collection item that an `IncludeOnly` rule leaves out, at any depth
of nested objects and collections, because the write keeps that object or
collection as stored. For example, an `IncludeOnly` rule that leaves out a
Course's required `identificationCodes` collection lets an update send an item
with its `courseIdentificationSystemDescriptor` key and without its required
`identificationCode`, and the item keeps its stored code. A submitted value is
still validated, as for a hidden optional scalar, and the write ignores it. A
scalar that identifies the resource, including a descriptor's `namespace` and
`codeValue`, or that identifies a reference stays required, as do the key
members of a collection item. The loaded profile lists them in each collection
rule (6.2.4), and request validation reads them for every other collection from
the compiled relational model of the request's mapping set. A POST that creates
the resource therefore reaches this check and returns `data-policy-enforced`,
not `data-validation-failed`. Every other required member is still required by
schema validation, including a collection, object or reference that an
`IncludeOnly` rule leaves out, the required members inside an extension that an
`IncludeOnly` rule leaves out, or a reference that a `<Property>` rule of an
`ExcludeOnly` rule lists. A `<Property>` element that names a collection or an
embedded object is loaded as a collection or object rule, so under `ExcludeOnly`
it lists the member as above.

**Note:** Update (PUT) behavior is different, and so is a POST that updates an
existing resource. The creatability check on the resource itself does not
apply, so an update that satisfies schema validation is allowed even if the
profile excludes required members: the existing resource already has those
values stored. Under the rule above, an update may omit the required
collections and objects that an `ExcludeOnly` rule lists and the required
scalars the profile hides; it must still carry every other required member. An
update still checks creatability for each visible embedded object or collection
item it adds that is not stored yet, including one inside a visible extension,
so a new collection item that omits a hidden required scalar is refused, while
a matched item keeps the stored value.

If a profile makes a resource non-creatable, a POST that would create a new
resource returns a **400 Bad Request** with a `DataPolicyException`:

```json
{
    "detail": "The data cannot be saved because a data policy has been applied to the request that prevents it.",
    "type": "urn:ed-fi:api:data-policy-enforced",
    "title": "Data Policy Enforced",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "The Profile definition for 'Student-Exclude-Required' excludes (or does not include) one or more required data elements needed to create the resource."
    ]
}
```

For child items (collections/embedded objects), if the profile excludes required
members of a child type, adding those child items also triggers this error:

```json
{
    "detail": "The data cannot be saved because a data policy has been applied to the request that prevents it.",
    "type": "urn:ed-fi:api:data-policy-enforced",
    "title": "Data Policy Enforced",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "The Profile definition for 'Student-Exclude-Required' excludes (or does not include) one or more required data elements needed to create a child item of type 'StudentAddress' in the resource."
    ]
}
```

**ODS/API Reference:** `ProfileBasedCreateEntityDecorator.cs` and
`ProfileResourceContentTypes.IsCreatable()` implement this validation.

#### 6.2.2 Optional Field Stripping

For **optional** fields that the profile excludes, DMS silently strips those
fields (similar to existing overpost removal). This ensures:

- Clients don't need to know exactly which optional fields a profile allows
- Existing integrations continue to work when profiles are applied

**Example:**

Profile `Student-Exclude-BirthDate` excludes `birthDate` from writes.
Since `birthDate` is a required field for Student, this profile would make
the resource **non-creatable** (see 6.2.1 above).

For a profile that excludes an **optional** field like `middleName`:

```json
// Client sends:
{
  "studentUniqueId": "12345",
  "firstName": "John",
  "lastSurname": "Doe",
  "birthDate": "2010-05-15",
  "middleName": "William"  // Optional field excluded by profile
}

// DMS processes as:
{
  "studentUniqueId": "12345",
  "firstName": "John",
  "lastSurname": "Doe",
  "birthDate": "2010-05-15"
  // middleName silently removed
}
```

The stripped optional fields are not persisted, and the client receives a
normal success response (201 Created or 200 OK).

#### 6.2.3 Collection Item Filter Enforcement

For collections with descriptor-based item filters (see Section 7.3), a
submitted item that fails the filter makes the write fail with
`data-validation-failed` (HTTP 400), with a validation error for the item's
request path. For example, if a profile only allows Physical addresses, a POST
or PUT that submits a Billing or Home address is rejected, and DMS persists
none of the request.

The filter treats stored items differently. A PUT keeps the stored items the
filter hides, such as a stored Home address, as they are, because the client
can neither see nor change them (see Item Matching for Merge in 6.2.4).

#### 6.2.4 PUT Merge Behavior for Excluded Fields

During PUT operations, excluded fields behave differently depending on whether
they are **key fields** (part of the natural key/identity) or **non-key fields**:

##### Non-Key Field Exclusion (Preserved)

When a profile excludes a **non-key** property within a collection item, the
excluded property's value from the **existing document** is preserved during
PUT. This mirrors ODS/API behavior where `SynchronizeTo` skips excluded
non-key properties, leaving existing values in place.

**Example:** A profile excludes `nameOfCounty` from addresses (a non-key field):

- POST with full data: `nameOfCounty: "Travis"` is saved
- PUT with different value: `nameOfCounty: "Harris"` is ignored
- Result: `nameOfCounty: "Travis"` is preserved from existing document

##### Key Field Exclusion (Not Supported)

Excluding a **key field** (part of the collection item's natural key) is
**not supported** for PUT merge. Key fields determine which existing item
the incoming item should be matched against.

As in the ODS/API, a key field is an identity member of its collection item,
so an `ExcludeOnly` rule inside the item cannot exclude it: a `<Property>` rule
that lists it, or an `<Object>` rule that lists an object holding it (such as
`assessmentReference` on `requiredAssessments`), makes the profile invalid. DMS
rejects such a profile when it loads, from the key paths the compiled relational
mapping set binds to each collection table, the same keys a PUT merge matches
on: the collection's `arrayUniquenessConstraints` or, for an item with none, the
identity of its one document reference (such as `classPeriodReference` on
BellSchedule `classPeriods`). A request that names such a profile answers 406 (8.1,
[Profile-Validation-Rules.md](./Profile-Validation-Rules.md)). A rule that
excludes the whole collection is valid, because a write keeps its items as
stored and never matches them.

As in the ODS/API, an `IncludeOnly` rule inside a collection item always
includes the item's key fields, on read and write, so a write matches the items
by them. When the profile loads, DMS adds the key fields such a rule leaves out,
at any depth and on both content types, from the same compiled key paths. A key
field that an `IncludeOnly` collection rule does not name is added to it as a
`<Property>` rule, either the field itself or the reference that holds it, so a
key reference such as `assessmentReference` on `requiredAssessments` is included
in full. A key field inside an object that is not a reference, which the
relational mapping inlines into the item's table, is added through an
`IncludeOnly` `<Object>` rule for that object that holds only the key fields
inside it, so the object's other members stay hidden on read and write. When an
`IncludeOnly` `<Object>` rule names the reference or the object, under a
collection rule of any `memberSelection`, the key fields it leaves out are added
to that rule instead, and its other members keep their own rules. An
`IncludeAll` or `ExcludeOnly` `<Object>` rule already shows the key fields. A
collection of scalar items, such as descriptor URIs, is keyed by the item
itself, which the rule that lists the collection already includes.

The write still checks, before it shapes the request, that every visible
collection keeps its key fields, and refuses the write with a server error
otherwise. With the key fields added at load and key exclusions rejected at load,
no loaded profile reaches that refusal.

**Key fields for collections** are defined by the `ArrayUniquenessConstraint`
in the ApiSchema. For example, for addresses, the key fields are:

- `addressTypeDescriptor`
- `city`
- `postalCode`
- `stateAbbreviationDescriptor`
- `streetNumberName`

**Non-key fields** (which CAN be excluded and preserved) include:

- `nameOfCounty`
- `congressionalDistrict`
- `latitude`
- `longitude`
- etc.

##### Item Matching for Merge

To preserve excluded non-key fields, DMS matches each incoming collection item
with a stored item by the collection's compiled semantic identity: the key
fields the compiled relational mapping binds to the collection table, from the
collection's `arrayUniquenessConstraints` or, for an item with none, the
identity of its one document reference (see Key Field Exclusion above).

An `ItemFilter` controls which stored items are visible and which incoming
items a writable profile accepts. A submitted item that fails the filter makes
the write fail with `data-validation-failed`. The write matches each accepted
item to a visible stored item by its key fields, and keeps the stored items the
filter hides as they are. Several visible items can share the filter's value,
such as two `Physical` addresses, and each is matched by its own key fields.

**Merge Process:**

1. Fetch the existing document from the database
2. For each collection, separate the stored items the profile shows, through
   its member rules and any `ItemFilter`, from those it hides
3. For each visible incoming item, find the visible stored item with the same
   key fields:
   a. A matched item keeps the stored values of the members the profile hides,
      such as excluded non-key properties
   b. An unmatched item is a new item, which the write inserts only when the
      profile can create it (6.2.1)
4. Keep each hidden stored item as stored, and remove each visible stored item
   the request does not match
5. Continue with normal PUT processing

**ODS/API Reference:** The `SynchronizeTo` method in entity mappings implements
this behavior by conditionally skipping assignment of excluded properties,
while the `MapTo` method always assigns primary key properties regardless of
profile exclusions.

---

## 7. Property and Element Filtering

### 7.1 Property Types

The `<Property>` element is used to filter all scalar-like properties,
including:

| Property Type | Example | Filtered Via |
|---------------|---------|--------------|
| Scalar | `firstName`, `birthDate` | `<Property name="..." />` |
| Descriptor | `gradeTypeDescriptor` | `<Property name="..." />` |
| Reference | `schoolReference` | `<Property name="..." />` |

**Note:** There is no dedicated `<Reference>` element. References are filtered
using the standard `<Property>` element just like scalar properties.

A `<Property>` element that names a collection or an embedded object, such as
`gradeLevels` or `contentStandard`, excludes the whole member under
`ExcludeOnly` and makes the profile invalid under `IncludeOnly`, as in the
ODS/API (see 6.2.1). Use a `<Collection>` or `<Object>` element to include one.
Under an `IncludeOnly` rule inside a member that an `ExcludeOnly` rule lists,
such as an `IncludeOnly` `contentStandard` object in a LearningStandard
`ExcludeOnly` rule, the element is valid: the member is excluded whole, and the
ODS/API leaves it out before it reads the rules under it. The element is also
valid inside an element that an earlier element for the same member displaces,
which never applies (see 6.2.1).

### 7.2 Collection-Level Rules

Whether a `<Collection>` element includes or excludes its collection depends on
the `memberSelection` of the parent rule that lists it, as in the ODS/API:

- Under an `IncludeOnly` or `IncludeAll` parent, the collection is visible and
  its own `memberSelection` filters each item.
- Under an `ExcludeOnly` parent, the collection is excluded in full, whatever
  its own `memberSelection`, item filter or child elements. A GET leaves it
  out, a PUT or a POST that updates keeps it as stored whatever the request
  sends for it, or when the request omits it, and a POST that creates a
  resource is refused with `data-policy-enforced` when the collection is
  required (see 6.2.1). An excluded collection inside a visible collection
  item is kept only as long as that item is. A write that matches the item
  keeps the excluded collection. A write that removes the item deletes it with
  everything stored under it, excluded collection included, whether the write
  leaves the item out, sends its collection empty, or omits the visible
  extension that holds the item's collection (7.5).

On a visible collection, the collection's own `memberSelection` applies:

| Value | Behavior |
|-------|----------|
| `IncludeAll` | Include entire collection with all items |
| `IncludeOnly` | Include collection, filter to specified properties and the item's key members (6.2.4) |
| `ExcludeOnly` | Include collection, exclude specified properties |

For example, this rule excludes `addresses`, although the collection's own
element includes all its members:

```xml
<ReadContentType memberSelection="ExcludeOnly">
    <Property name="nameOfInstitution" />
    <Collection name="addresses" memberSelection="IncludeAll" />
</ReadContentType>
```

To keep `addresses` and filter its items, list it under a parent that includes
it, such as an `IncludeAll` parent:

```xml
<ReadContentType memberSelection="IncludeAll">
    <Collection name="addresses" memberSelection="ExcludeOnly">
        <Property name="nameOfCounty" />
    </Collection>
</ReadContentType>
```

**Note:** `ExcludeAll` is defined in the ODS XSD schema but throws
`NotImplementedException` at runtime. DMS should not support `ExcludeAll`
to maintain compatibility with ODS/API behavior.

### 7.3 Descriptor-Based Item Filtering

Collections can filter items based on descriptor property values. This allows
profiles to include or exclude specific collection items based on their
descriptor values (e.g., only include Physical addresses).

#### Filter XML Structure

The `<Filter>` element is placed inside a `<Collection>` element:

```xml
<Collection name="CollectionName" memberSelection="IncludeOnly|ExcludeOnly">
    <Property name="PropertyName" />
    <!-- ... more properties ... -->
    <Filter propertyName="DescriptorPropertyName" filterMode="IncludeOnly|ExcludeOnly">
        <Value>uri://ed-fi.org/DescriptorName#Value1</Value>
        <Value>uri://ed-fi.org/DescriptorName#Value2</Value>
    </Filter>
</Collection>
```

#### Filter Attributes

| Attribute | Required | Description |
|-----------|----------|-------------|
| `propertyName` | Yes | Descriptor property to filter on |
| `filterMode` | Yes | `IncludeOnly` (whitelist) or `ExcludeOnly` (blacklist) |
| `<Value>` | Yes (1+) | Full descriptor URI(s) to match |

#### Example 1: IncludeOnly Mode (Whitelist)

Only include addresses with `AddressTypeDescriptor` values A2 or A4:

```xml
<Profile name="Test-Profile-Resource-Child-Collection-Filtered-To-IncludeOnly-Specific-Descriptors">
    <Resource name="School">
        <ReadContentType memberSelection="IncludeOnly">
            <Collection name="EducationOrganizationAddresses" memberSelection="IncludeOnly">
                <Property name="StreetNumberName" />
                <Property name="City" />
                <Property name="StateAbbreviationDescriptor" />
                <Filter propertyName="AddressTypeDescriptor" filterMode="IncludeOnly">
                    <Value>uri://ed-fi.org/AddressTypeDescriptor#A2</Value>
                    <Value>uri://ed-fi.org/AddressTypeDescriptor#A4</Value>
                </Filter>
            </Collection>
        </ReadContentType>
    </Resource>
</Profile>
```

**Behavior:** Only address items where `AddressTypeDescriptor` equals A2 or A4
are returned. All other addresses are filtered out.

#### Example 2: ExcludeOnly Mode (Blacklist)

Exclude addresses with Billing, Home, or Mailing types (effectively keeping
only Physical):

```xml
<Profile name="Test-StudentEducationOrganizationAssociation-Exclude-All-Addrs-Except-Physical">
    <Resource name="StudentEducationOrganizationAssociation">
        <ReadContentType memberSelection="IncludeOnly">
            <Collection name="StudentEducationOrganizationAssociationAddresses" memberSelection="IncludeOnly">
                <Filter propertyName="AddressTypeDescriptor" filterMode="ExcludeOnly">
                    <Value>uri://ed-fi.org/AddressTypeDescriptor#Billing</Value>
                    <Value>uri://ed-fi.org/AddressTypeDescriptor#Home</Value>
                    <Value>uri://ed-fi.org/AddressTypeDescriptor#Mailing</Value>
                </Filter>
            </Collection>
        </ReadContentType>
    </Resource>
</Profile>
```

**Behavior:** Address items with Billing, Home, or Mailing types are excluded.
All other addresses (e.g., Physical) are returned.

#### Filter Processing Flow

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                    Collection Item Filter Processing                        │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  For each item in collection:                                               │
│                                                                             │
│  ┌─────────────────────────────────────────┐                                │
│  │  Get item's descriptor value            │                                │
│  │  (e.g., item.AddressTypeDescriptor)     │                                │
│  └────────────────┬────────────────────────┘                                │
│                   │                                                         │
│                   ▼                                                         │
│  ┌─────────────────────────────────────────┐                                │
│  │  Is filterMode IncludeOnly?             │                                │
│  └────────────────┬────────────────────────┘                                │
│                   │                                                         │
│          ┌───────┴───────┐                                                  │
│         Yes              No (ExcludeOnly)                                   │
│          │               │                                                  │
│          ▼               ▼                                                  │
│  ┌───────────────┐  ┌───────────────┐                                       │
│  │ Value in list?│  │ Value in list?│                                       │
│  └───────┬───────┘  └───────┬───────┘                                       │
│          │                  │                                               │
│     ┌────┴────┐        ┌────┴────┐                                          │
│    Yes        No      Yes        No                                         │
│     │         │        │         │                                          │
│     ▼         ▼        ▼         ▼                                          │
│  ┌──────┐ ┌──────┐  ┌──────┐ ┌──────┐                                       │
│  │INCLUDE│ │EXCLUDE│ │EXCLUDE│ │INCLUDE│                                    │
│  └──────┘ └──────┘  └──────┘ └──────┘                                       │
│                                                                             │
└─────────────────────────────────────────────────────────────────────────────┘
```

#### Data Structure for Filter

```csharp
public record CollectionItemFilter(
    string PropertyName,           // e.g., "AddressTypeDescriptor"
    FilterMode FilterMode,         // IncludeOnly or ExcludeOnly
    IReadOnlyList<string> Values   // Full descriptor URIs
);

public enum FilterMode { IncludeOnly, ExcludeOnly }
```

#### Implementation Considerations

1. **Descriptor URI matching**: Values are full URIs
   (e.g., `uri://ed-fi.org/AddressTypeDescriptor#Physical`).
   Matching is **case-sensitive** (consistent with ODS/API behavior).

2. **Single filter per collection**: The XSD schema specifies `maxOccurs="1"` for
   the `<Filter>` element. Each collection can have at most one filter.

3. **Empty result**: If all items are filtered out, return an empty array
   `[]`, not `null`.

4. **Missing descriptor**: If an item doesn't have the filtered descriptor
   property, behavior depends on filterMode:
   - `IncludeOnly`: Exclude the item (doesn't match any allowed value)
   - `ExcludeOnly`: Include the item (doesn't match any excluded value)

5. **Write operations**: For POST/PUT, a submitted collection item that fails
   the filter makes the write fail with `data-validation-failed` (HTTP 400). For
   example, if a profile only allows Physical addresses, a request that submits
   a Billing or Home address is rejected. A PUT keeps the stored items the
   filter hides as they are (6.2.3).

### 7.4 Nested Object Filtering

Profiles support filtering properties within nested objects using the
`<Object>` element. Objects can be nested recursively to any depth.

#### Object XML Structure

```xml
<ReadContentType memberSelection="IncludeOnly|ExcludeOnly|IncludeAll">
    <Object name="NestedObjectName" memberSelection="IncludeOnly|ExcludeOnly|IncludeAll">
        <Property name="PropertyName" />
        <Object name="DeeplyNestedObject" memberSelection="...">
            <!-- Can nest further -->
        </Object>
        <Collection name="NestedCollection" memberSelection="...">
            <!-- Collections within objects -->
        </Collection>
    </Object>
</ReadContentType>
```

#### Member Selection Modes for Objects

As with collections (7.2), the parent rule decides whether an `<Object>`
element includes or excludes the object. Under an `ExcludeOnly` parent, a
listed object is excluded in full, whatever its own `memberSelection` and child
elements: a GET leaves it out, a PUT or a POST that updates keeps it as stored,
including any reference inside it, even when the request omits it, and a POST
that creates a resource is refused with `data-policy-enforced` when the object
is required. An object that carries the resource's identity, such as
`schoolReference` on a StudentSchoolAssociation, cannot be listed: as in the
ODS/API, listing it excludes an identity member, so the profile is rejected when
it loads and a request that names it answers 406 (8.1,
[Profile-Validation-Rules.md](./Profile-Validation-Rules.md)).

Under an `IncludeOnly` or `IncludeAll` parent, the object is visible and its
own mode filters its members:

| Mode | Behavior |
|------|----------|
| `IncludeOnly` | Only listed properties/objects/collections included |
| `ExcludeOnly` | Listed items excluded, all others included |
| `IncludeAll` | All properties included (can filter child elements) |

#### Example 1: Exclude Specific Properties from Nested Object

Exclude the `Title` property from the `AssessmentContentStandard` nested object:

```xml
<Profile name="Assessment-Writable-Includes-Non-Creatable-Embedded-Object">
    <Resource name="Assessment">
        <WriteContentType memberSelection="IncludeAll">
            <Object name="AssessmentContentStandard" memberSelection="ExcludeOnly">
                <Property name="Title" />
            </Object>
        </WriteContentType>
    </Resource>
</Profile>
```

**Behavior:** All properties of `AssessmentContentStandard` are included
except `Title`. The `IncludeAll` parent keeps the object visible; under an
`ExcludeOnly` parent, the same `<Object>` element would exclude
`AssessmentContentStandard` in full.

#### Example 2: Include Only Specific Properties from Nested Object

Include only `MinimumWeight` from a deeply nested object:

```xml
<Profile name="Sample-Staff-Extension-Include-Only-Deeply">
    <Resource name="Staff">
        <ReadContentType memberSelection="IncludeOnly">
            <Extension name="Sample" memberSelection="IncludeOnly">
                <Object name="StaffPetPreference" memberSelection="IncludeOnly">
                    <Property name="MinimumWeight" />
                </Object>
            </Extension>
        </ReadContentType>
    </Resource>
</Profile>
```

**Behavior:** Only `MinimumWeight` is returned from `StaffPetPreference`.
Other properties like `MaximumWeight` are excluded.

#### Data Structure for Object Rules

```csharp
public record ObjectRule(
    string Name,
    MemberSelection MemberSelection,
    string? LogicalSchema,                        // Optional schema for extension objects
    IReadOnlyList<PropertyRule>? Properties,
    IReadOnlyList<ObjectRule>? NestedObjects,     // Recursive nesting
    IReadOnlyList<CollectionRule>? Collections,
    IReadOnlyList<ExtensionRule>? Extensions      // Extensions can appear in nested objects
);
```

### 7.5 Extension Filtering

Ed-Fi extensions are filtered using the `<Extension>` element, which works
similarly to `<Object>` but targets extension namespaces.

The parent rule decides whether an `<Extension>` element includes or excludes
the extension:

- Under an `ExcludeOnly` parent, a listed extension is excluded in full,
  whatever its own `memberSelection` and child elements. A GET leaves it out
  and omits `_ext` when no extension remains. A PUT or a POST that updates
  keeps the stored extension data, whatever the request sends for it. A
  reference the request submits inside the excluded extension is ignored, so
  it is not resolved. As in the ODS/API, a listed extension does not make a
  resource non-creatable; a POST that creates the resource stores no data for
  it. A visible extension is different: a write that adds an embedded object
  or collection item inside it still checks that object or item's
  creatability. A PUT or a POST that updates and omits a visible extension
  clears the members the profile shows and keeps the ones it hides, such as an
  excluded object or the items of an excluded collection; the stored extension
  is removed only when it holds nothing hidden. When the extension is kept, the
  members the schema requires keep their stored values, so the stored document
  stays valid, and its visible collections are merged as though the request
  sent them empty, except that a required collection keeps its items. A
  visible item removed this way is deleted with everything stored under it,
  including a collection the profile excludes inside the item (7.2), so such a
  collection does not keep the extension. A required member of an optional
  object inside the extension is kept only when that object is kept for its
  own hidden data. For example, a profile that excludes `schoolDistricts` from
  the Sample address extension keeps the required `onBusRoute` when a write
  omits the extension.
- An extension the `ExcludeOnly` parent does not list is included with all its
  members.
- Under an `IncludeOnly` parent, only listed extensions are included, and
  under an `IncludeAll` parent every extension is included. A listed
  extension's own `memberSelection` filters its members.

Select an extension with an `<Extension>` element that names its namespace.
The `_ext` member is the structural wrapper that holds the namespaces. A
`Property`, `Object` or `Collection` rule that names `_ext` at any depth makes
the profile invalid at load with an Error. For example,
`<Collection name="_ext" memberSelection="IncludeAll"/>` rejects the profile,
and `<Extension name="Sample" memberSelection="IncludeAll"/>` selects the
Sample extension.

This rule keeps reads and writes consistent. A write would treat a rule naming
`_ext` as an ordinary member and could remove the submitted wrapper. A read
projects `_ext` only through `<Extension>` elements and would still return it.

#### Extension XML Structure

```xml
<ReadContentType memberSelection="IncludeOnly">
    <Extension name="ExtensionNamespace" memberSelection="IncludeOnly|ExcludeOnly|IncludeAll">
        <Property name="ExtensionProperty" />
        <Object name="ExtensionObject" memberSelection="...">
            <!-- Nested object within extension -->
        </Object>
        <Collection name="ExtensionCollection" memberSelection="...">
            <!-- Collection within extension -->
        </Collection>
    </Extension>
</ReadContentType>
```

#### Example: Filter Extension Properties

```xml
<Profile name="Student-Extension-Filtered">
    <Resource name="Student">
        <ReadContentType memberSelection="IncludeAll">
            <Extension name="Sample" memberSelection="IncludeOnly">
                <Property name="PetName" />
                <!-- Other Sample extension properties excluded -->
            </Extension>
        </ReadContentType>
    </Resource>
</Profile>
```

**Behavior:** All core Student properties are included, but only `PetName` from
the Sample extension is returned.

#### Data Structure for Extension Rules

```csharp
public record ExtensionRule(
    string Name,                                    // Extension namespace (e.g., "Sample")
    MemberSelection MemberSelection,
    string? LogicalSchema,                          // Optional schema for extension definitions
    IReadOnlyList<PropertyRule>? Properties,
    IReadOnlyList<ObjectRule>? Objects,
    IReadOnlyList<CollectionRule>? Collections
);
```

### 7.6 Complete Data Structures

The complete data structure including all element types:

```csharp
public record ContentTypeDefinition(
    MemberSelection MemberSelection,
    IReadOnlyList<PropertyRule> Properties,
    IReadOnlyList<ObjectRule> Objects,
    IReadOnlyList<CollectionRule> Collections,
    IReadOnlyList<ExtensionRule> Extensions
);
```

---

## 8. Error Handling

### 8.1 Graceful Failure for Invalid Profiles

While profiles are validated when inserted into CMS, DMS must still handle
invalid or misconfigured profiles gracefully at runtime. This could occur due to:

- Data corruption
- Manual database modifications

When DMS encounters an invalid profile, it should return an appropriate error
response (see 8.2) rather than throwing an unhandled exception.

A profile whose definition fails to parse, or fails validation against the API
schema (see Profile-Validation-Rules.md), is rejected when DMS loads the
profile catalog. DMS logs XML parse failures at Warning and schema validation
failures at Error. As in the ODS/API, it keeps a rejected profile out of
discovery, OpenAPI and profile selection, but remembers that it exists.
Rejected and unknown profiles are then answered differently:

- A GET whose `Accept` header selects a rejected profile (section 2.2), or a PUT
  or POST whose `Content-Type` header names one, answers 406, saying the profile
  is configured but invalid. Only the entry a GET selects can produce this 406.
  A rejected profile listed after the selected one, or only with `q=0`, does not
  cause it. Profile names in headers match case-insensitively, and a rejected
  name is checked first, as in the ODS/API: when CMS holds a loaded profile and
  a rejected one whose names differ only in case, a header naming either
  spelling answers the rejected 406. A selected or named profile the catalog
  does not list answers 406 for GET and 415 for POST/PUT, saying the profile is
  not supported by this host.
- Every resource request from a client that has a rejected profile assigned
  answers 406, whatever the resource, method or profile header, saying the
  assigned profile is configured but invalid. DMS checks the assignments
  separately from the header, so this holds when the `Accept` header selects a
  valid profile, mentions a profile only with `q=0`, or selects none. It takes
  precedence over profile selection. A malformed profile header is still
  answered 400 first. The ODS/API also refuses these requests, but through an
  unhandled exception that answers 500; DMS answers 406 instead.
- DELETE and Change Query requests apply no profile. Both refuse a client that
  has a rejected profile assigned. The check runs on resource DELETE requests
  and on the resource Change Query GETs for `/deletes` and `/keyChanges`. The
  fixed `availableChangeVersions` endpoint uses a separate pipeline. Each
  request that reaches the check resolves the client's application context and
  then its cached profile assignments, including for a client with no profiles
  assigned. A missing application context answers 401. An unavailable
  application context answers 503, as does a failed Configuration Service lookup
  of the assignments on a cache miss. The check fails closed. Earlier releases
  resolved the application context in these pipelines only when the resource
  used ownership-based authorization. A Change Query GET also checks the profile
  its `Accept` header selects (section 2.2), as the ODS/API checks a profile
  header before it dispatches the request. A malformed header answers 400, a
  rejected name 406 configured but invalid, and an unknown name 406 not
  supported by this host. A writable header naming a loaded profile answers 400,
  as on other GETs. A readable header that names a loaded profile, or standard
  JSON, gets the usual Change Query response without the profile. DELETE ignores
  profile headers.
- A profile CMS lists but answers 404 for is absent, not rejected, and an
  assigned profile id the catalog does not list is still dropped.

### 8.2 Error Response Matrix

The following error responses match the ODS/API implementation, except that a
client with an invalid profile assigned is answered 406 where the ODS/API
fails with an unhandled 500, and the check order differs as noted below the
table:

| Scenario | HTTP | Error Type |
|----------|------|------------|
| `Content-Type` (POST/PUT) that is not a valid media type, including malformed parameters on a profile media type | 415 | `unsupported-media-type` |
| Profile media type doesn't match the Ed-Fi profile format (parameters after `;` are not checked) | 400 | `profile:invalid-profile-usage` |
| Invalid usage type in header (not "readable"/"writable") | 400 | `profile:invalid-profile-usage` |
| Wrong usage type for HTTP method (writable with GET) | 400 | `profile:invalid-profile-usage` |
| Wrong usage type for HTTP method (readable with POST/PUT) | 400 | `profile:invalid-profile-usage` |
| Resource in header doesn't match requested resource | 400 | `profile:invalid-profile-usage` |
| Profile doesn't cover the requested resource | 400 | `profile:invalid-profile-usage` |
| Profile doesn't exist (GET) | 406 | `profile:invalid-profile-usage` |
| Profile doesn't exist (POST/PUT) | 415 | `profile:invalid-profile-usage` |
| Profile selected by `Accept` (GET) or named in `Content-Type` (PUT, POST) is misconfigured/invalid | 406 | `profile:invalid-profile-usage` |
| Client has a misconfigured/invalid profile assigned (any resource request) | 406 | `profile:invalid-profile-usage` |
| Resource not available for usage type in profile | 405 | `profile:method-usage` |
| Multiple profiles assigned, none specified | 403 | `security:data-policy:incorrect-usage` |
| Client not authorized for specified profile | 403 | `security:data-policy:incorrect-usage` |
| Profile excludes required members (non-creatable) | 400 | `data-policy-enforced` |
| Profile excludes required child item members | 400 | `data-policy-enforced` |
| Profile data unavailable from the Configuration Service (any failure other than a 404 for a single profile, including timeout, transport, malformed response, or a 404 for the application) | 503 | `service-unavailable` |
| Relational mapping set unavailable while DMS builds the profile catalog | 503 | `service-unavailable` |

**Note:** All error types use the `urn:ed-fi:api:` prefix.

**Note:** The checks run in this order on a resource request. On POST and PUT,
the whole `Content-Type` value, parameters included, must first parse as a
supported media type, or the request answers 415 before any profile lookup. A
client with a rejected profile assigned is then answered 406, whatever the
method or header, so on a write it gets 406 even when the header names an
unknown profile. After those checks, a header that matches the profile format
is resolved in this order, answering the first failure: a profile name the
catalog rejected (406), an unknown profile name (406 for GET, 415 for POST and
PUT), a profile not assigned to the client when an assigned profile covers the
resource and method (403), a resource that doesn't match the requested resource
(400), a usage type that doesn't suit the method (400), and a profile that
doesn't cover the resource (400, or 403 under the same assignment condition).
So a GET whose `Accept` header names a rejected profile with writable usage
answers 406 in DMS. The ODS/API checks the usage type first and answers 400.
Change Query GETs use the narrower checks described in section 8.1 instead of
this sequence.

**Note:** The 503 rows apply to resource requests, token info, and the profile
metadata endpoints. A failed fetch of profile data from the Configuration
Service answers 503 rather than any of the profile answers above. Building a
non-empty catalog also resolves the deployment's relational mapping set, whose
compiled collection keys validate each profile. See
[Profile-Validation-Rules.md](./Profile-Validation-Rules.md). When that mapping
set is unavailable, DMS logs the cause and answers 503. The profile cache stores
only completed catalogs. A request that needs the catalog after a failed build
starts another build. A mapping set provider with a nonzero
`MappingPacks:FailureCooldownSeconds` returns its cached mapping failure until
the cooldown expires.

### 8.3 Error Response Format

All profile-related errors return a **Problem Details** JSON structure
following RFC 7807 format:

```json
{
    "detail": "Human-readable explanation of the error",
    "type": "urn:ed-fi:api:{error-type}",
    "title": "Short summary of the problem",
    "status": 400,
    "correlationId": "unique-request-id",
    "errors": [
        "Specific error message(s)"
    ]
}
```

### 8.4 Example Error Responses

#### Invalid Profile Header Format (400)

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "The format of the profile-based 'Accept' header was invalid."
    ]
}
```

#### Wrong Usage Type for HTTP Method (400)

For writable content-type with GET:

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "A profile-based content type that is writable cannot be used with GET requests."
    ]
}
```

For readable content-type with POST/PUT:

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "A profile-based content type that is readable cannot be used with POST requests."
    ]
}
```

#### Profile Doesn't Exist (406 for GET, 415 for POST/PUT)

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 406,
    "correlationId": "abc-123-def",
    "errors": [
        "The profile specified by the content type in the 'Accept' header is not supported by this host."
    ]
}
```

#### Profile Configured but Invalid (406)

A GET whose `Accept` header selects a rejected profile (section 2.2), or a PUT
or POST whose `Content-Type` header names one (the message then names
`Content-Type`):

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 406,
    "correlationId": "abc-123-def",
    "errors": [
        "The profile specified by the content type in the 'Accept' header is configured but invalid."
    ]
}
```

A request from a client that has a rejected profile assigned:

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 406,
    "correlationId": "abc-123-def",
    "errors": [
        "A profile assigned to the API client is configured but invalid."
    ]
}
```

#### Profile Doesn't Cover Resource (400)

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy. The resource is not contained by the profile used by (or applied to) the request.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "Resource 'Student' is not accessible through the 'Test-Profile' profile specified by the content type."
    ]
}
```

#### Resource Not Available for Usage Type (405)

When a profile covers a resource but not for the requested usage type
(e.g., profile defines only ReadContentType but client tries to POST):

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy. An attempt was made to access a resource that is not writable using the profile.",
    "type": "urn:ed-fi:api:profile:method-usage",
    "title": "Method Not Allowed with Profile",
    "status": 405,
    "correlationId": "abc-123-def",
    "errors": [
        "Resource class 'Student' is not writable using API profile 'Test-Profile'."
    ]
}
```

#### Multiple Profiles Assigned, None Specified (403)

```json
{
    "detail": "A data policy failure was encountered. The request was not constructed correctly for the data policy that has been applied to this data for the caller.",
    "type": "urn:ed-fi:api:security:data-policy:incorrect-usage",
    "title": "Data Policy Failure Due to Incorrect Usage",
    "status": 403,
    "correlationId": "abc-123-def",
    "errors": [
        "Based on profile assignments, one of the following profile-specific content types is required when requesting this resource: 'application/vnd.ed-fi.student.profile-a.readable+json', 'application/vnd.ed-fi.student.profile-b.readable+json'"
    ]
}
```

#### Client Not Authorized for Specified Profile (403)

Same response format as above - the error message lists the profiles that
ARE available to the client.

#### Resource Name Mismatch (400)

When the resource specified in the profile header doesn't match the endpoint:

```json
{
    "detail": "The request construction was invalid with respect to usage of a data policy.",
    "type": "urn:ed-fi:api:profile:invalid-profile-usage",
    "title": "Invalid Profile Usage",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "The resource specified by the profile-based content type ('School') does not match the requested resource ('Student')."
    ]
}
```

#### Profile Makes Resource Non-Creatable (400)

When a profile excludes required members, making the resource non-creatable:

```json
{
    "detail": "The data cannot be saved because a data policy has been applied to the request that prevents it.",
    "type": "urn:ed-fi:api:data-policy-enforced",
    "title": "Data Policy Enforced",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "The Profile definition for 'Student-Exclude-BirthDate' excludes (or does not include) one or more required data elements needed to create the resource."
    ]
}
```

#### Profile Makes Child Item Non-Creatable (400)

When a profile excludes required members of a child item type:

```json
{
    "detail": "The data cannot be saved because a data policy has been applied to the request that prevents it.",
    "type": "urn:ed-fi:api:data-policy-enforced",
    "title": "Data Policy Enforced",
    "status": 400,
    "correlationId": "abc-123-def",
    "errors": [
        "The Profile definition for 'Student-Exclude-AddressType' excludes (or does not include) one or more required data elements needed to create a child item of type 'StudentEducationOrganizationAssociationAddress' in the resource."
    ]
}
```

---

## 9. Caching Strategy

### 9.1 Cache Architecture

DMS caches all profiles for an application in a single cache entry, keyed by
`TenantId` and `ProfileName`.

Lifecycle expectations:

- Profile definitions are loaded once from CMS and cached with TTL.
- Parsed profile-specific resource models are built from those definitions and
cached alongside them with the same TTL.
- Per-request header parsing remains uncached and is evaluated on every call.

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                          Profile Caching Architecture                       │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  ┌─────────────────────────────────────────────────────────────────────┐    │
│  │  In-Memory Application Profiles Cache                               │    │
│  │  ┌─────────────────────────────────────────────────────────────┐    │    │
│  │  │  Key: (TenantId, ApplicationId)                             │    │    │
│  │  │  Value: Dictionary<ProfileName, ParsedProfileDefinition>    │    │    │
│  │  │  TTL: Configurable (default 30 minutes)                     │    │    │
│  │  └─────────────────────────────────────────────────────────────┘    │    │
│  └─────────────────────────────────────────────────────────────────────┘    │
│                                     │                                       │
│                                     │ Cache miss                            │
│                                     ▼                                       │
│  ┌─────────────────────────────────────────────────────────────────────┐    │
│  │  Configuration Service (CMS)                                        │    │
│  │  ┌─────────────────────────────────────────────────────────────┐    │    │
│  │  │  GET /v3/applications/{id}/profiles                         │    │    │
│  │  │  Returns: Array of all profiles for the application         │    │    │
│  │  └─────────────────────────────────────────────────────────────┘    │    │
│  └─────────────────────────────────────────────────────────────────────┘    │
│                                                                             │
└─────────────────────────────────────────────────────────────────────────────┘
```

### 9.2 Cache Flow

```text
┌─────────────┐     ┌─────────────────────────────────────────────────────────┐
│   Request   │     │                    DMS Profile Service                  │
│   with      │────>│                                                         │
│   Profile   │     │  1. Extract TenantId and ApplicationId from request     │
└─────────────┘     │  2. Check cache for (TenantId, ApplicationId)           │
                    │     │                                                   │
                    │     ├── Cache hit: Lookup profile by name from cache    │
                    │     │                                                   │
                    │     └── Cache miss:                                     │
                    │         a. Call CMS: GET /v3/applications/{id}/profiles │
                    │         b. Parse all profile XMLs                       │
                    │         c. Build and cache parsed profile definitions and resource models (same TTL) │
                    │         d. Build/reset profile-specific API metadata/OpenAPI cache entries (pre-warm optional) │
                    │         e. Store in cache as Dictionary<Name, Parsed>   │
                    │         f. Lookup requested profile by name             │
                    │                                                         │
                    │  3. Return ProfileContext for pipeline                  │
                    └─────────────────────────────────────────────────────────┘
```

### 9.3 Cache Configuration

```json
{
  "ProfileCache": {
    "ApplicationProfilesTtlSeconds": 1800
  }
}
```

**Note:** Default TTL of 30 minutes (1800 seconds) matches ODS/API behavior.

### 9.4 Cache Invalidation

| Trigger | Action |
|---------|--------|
| Profile updated in CMS | TTL expiration (eventual consistency) |
| Application profiles changed | TTL expiration (eventual consistency) |
| Manual cache clear | Admin endpoint or application restart |

**Note:** For immediate invalidation, consider implementing a webhook or
polling mechanism in a future iteration.

**Dependency failures:** A failed catalog or assignment fetch is never cached,
so the next request fetches again. An expired catalog is not served stale; a
failed refresh answers 503 (see 8.2). A Configuration Service 404 for a single
profile still means that profile is absent. A 404 for the application is a
failure, not "no profiles assigned": the application id comes from the
client's resolved application context, so the 404 means DMS and the
Configuration Service disagree.

**Assignments and the catalog:** An application's assigned profile ids and the
profile catalog are cached separately and expire independently. The ids are
correlated with the current catalog on each request, so an assigned profile
that a refreshed catalog rejects refuses the client at once, and one the
catalog repairs is applied again, without waiting for the assignments to
expire.

---

## 10. Implementation Components

### 10.1 New Files

| Location | File | Description |
|----------|------|-------------|
| Core | `Profile/ProfileContext.cs` | Context data structures |
| Core | `Profile/ProfileDefinitionParser.cs` | XML parser |
| Core | `Profile/ProfileResponseFilter.cs` | Response filtering logic |
| Core | `Profile/ProfileHeaderParser.cs` | Header parsing/validation |
| Core | `Profile/IProfileService.cs` | Profile resolution interface |
| Core | `Profile/ProfileService.cs` | Resolution with caching |
| Core | `Middleware/ProfileResolutionMiddleware.cs` | Pipeline middleware |
| Core | `Middleware/ProfileWriteValidationMiddleware.cs` | Write validation |
| Core.External | `Interface/IProfileCacheService.cs` | Cache abstraction |
| Frontend | `Infrastructure/ProfileCacheService.cs` | In-memory cache impl |

### 10.2 Modified Files

| Location | File | Change |
|----------|------|--------|
| Core | `Pipeline/RequestInfo.cs` | Add `ProfileContext?` property |
| Core | `ApiService.cs` | Add profile middleware |
| Core | `Handler/GetByIdHandler.cs` | Apply profile filtering |
| Core | `Handler/GetByQueryHandler.cs` | Apply profile filtering |
| Frontend | `appsettings.json` | Add cache configuration |

---

## 11. Sequence Diagrams

### 11.1 GET Request with Explicit Profile

```text
┌──────┐          ┌─────┐         ┌─────────────┐        ┌─────┐        ┌────────────┐
│Client│          │ DMS │         │ProfileService│        │Cache│        │    CMS     │
└──┬───┘          └──┬──┘         └──────┬──────┘        └──┬──┘        └─────┬──────┘
   │                 │                   │                  │                 │
   │ GET /students/123                   │                  │                 │
   │ Accept: application/vnd.ed-fi.student.exclude-birthdate.readable+json   │
   │────────────────>│                   │                  │                 │
   │                 │                   │                  │                 │
   │                 │ ParseHeader()     │                  │                 │
   │                 │──────────────────>│                  │                 │
   │                 │                   │                  │                 │
   │                 │                   │ GetAppProfiles() │                 │
   │                 │                   │─────────────────>│                 │
   │                 │                   │                  │                 │
   │                 │                   │   Cache miss     │                 │
   │                 │                   │<─────────────────│                 │
   │                 │                   │                  │                 │
   │                 │                   │ GET /v3/applications/{id}/profiles│
   │                 │                   │────────────────────────────────────>
   │                 │                   │                  │                 │
   │                 │                   │                  │  [All Profiles] │
   │                 │                   │<────────────────────────────────────
   │                 │                   │                  │                 │
   │                 │                   │ Parse & cache all│                 │
   │                 │                   │─────────────────>│                 │
   │                 │                   │                  │                 │
   │                 │                   │ Lookup by name   │                 │
   │                 │                   │─────────────────>│                 │
   │                 │                   │                  │                 │
   │                 │  ProfileContext   │                  │                 │
   │                 │<──────────────────│                  │                 │
   │                 │                   │                  │                 │
   │                 │ Fetch document from repository       │                 │
   │                 │─────────────────────────────────────────────────────>  │
   │                 │                   │                  │                 │
   │                 │ Apply ProfileResponseFilter          │                 │
   │                 │───────┐           │                  │                 │
   │                 │       │           │                  │                 │
   │                 │<──────┘           │                  │                 │
   │                 │                   │                  │                 │
   │  Filtered JSON  │                   │                  │                 │
   │<────────────────│                   │                  │                 │
   │                 │                   │                  │                 │
```

### 11.2 POST Request with Profile Validation

```text
┌──────┐          ┌─────┐         ┌─────────────┐        ┌──────────┐
│Client│          │ DMS │         │ProfileService│        │Repository│
└──┬───┘          └──┬──┘         └──────┬──────┘        └────┬─────┘
   │                 │                   │                    │
   │ POST /students  │                   │                    │
   │ Content-Type: application/vnd.ed-fi.student.exclude-birthdate.writable+json
   │ Body: { ... }   │                   │                    │
   │────────────────>│                   │                    │
   │                 │                   │                    │
   │                 │ ParseHeader()     │                    │
   │                 │──────────────────>│                    │
   │                 │                   │                    │
   │                 │  ProfileContext   │                    │
   │                 │<──────────────────│                    │
   │                 │                   │                    │
   │                 │ ValidateAuthorization()                │
   │                 │──────────────────>│                    │
   │                 │      OK           │                    │
   │                 │<──────────────────│                    │
   │                 │                   │                    │
   │                 │ JSON Schema Validation                 │
   │                 │ (existing middleware)                  │
   │                 │───────┐           │                    │
   │                 │       │           │                    │
   │                 │<──────┘           │                    │
   │                 │                   │                    │
   │                 │ Profile Write Validation               │
   │                 │ (strip excluded fields)                │
   │                 │───────┐           │                    │
   │                 │       │           │                    │
   │                 │<──────┘           │                    │
   │                 │                   │                    │
   │                 │ UpsertDocument()  │                    │
   │                 │───────────────────────────────────────>│
   │                 │                   │                    │
   │                 │      Success      │                    │
   │                 │<───────────────────────────────────────│
   │                 │                   │                    │
   │  201 Created    │                   │                    │
   │<────────────────│                   │                    │
   │                 │                   │                    │
```

---

## 12. Profile-Specific OpenAPI Schemas

### 12.1 Overview

ODS/API publishes profile-specific OpenAPI documents that reflect the
constrained resource schemas for each profile. DMS must provide equivalent
functionality to enable client code generation and API documentation.

### 12.2 Endpoint

```text
GET /metadata/data/v3/profiles/{profileName}/swagger.json
```

### 12.3 Runtime Generation

DMS must generate profile-specific OpenAPI documents at runtime because:

1. Profiles are stored in CMS and can be created/modified dynamically
2. The base OpenAPI schema is already generated at runtime from ApiSchema
3. Profile definitions are fetched and cached from CMS

### 12.4 Schema Modification Approach

For each profile, DMS generates a modified OpenAPI document by:

1. Starting with the base resource OpenAPI schema
2. Applying profile rules to filter properties:
   - `IncludeOnly`: Remove properties not in the allowed list
   - `ExcludeOnly`: Remove properties in the excluded list
3. Generating separate schemas for readable vs writable content types
4. Updating `required` arrays to reflect profile constraints
5. Adding profile-specific content type headers to operations

### 12.5 Response Structure

The generated OpenAPI document follows standard OpenAPI 3.0 format with:

- Profile name in the `info.title`
- Only resources covered by the profile included
- Schema properties filtered per profile rules
- Appropriate `Accept`/`Content-Type` headers documented

### 12.6 Caching

Profile OpenAPI documents should be cached with the same TTL as profile
definitions (default 30 minutes) to avoid regeneration on every request.

---

## 13. OpenAPI Schema Transformation Rules

### 13.1 Overview

When generating profile-specific OpenAPI specifications, DMS applies a
multi-step transformation pipeline to the base API schema. This section
documents the detailed rules and logic for creating profile-filtered schemas.

### 13.2 Transformation Pipeline

The transformation follows a 7-step pipeline:

1. **Filter Paths** - Remove paths for resources not covered by the profile and disallowed operations
2. **Remove Unused Parameters** - Clean up component parameters no longer referenced
3. **Remove Unused Schemas (First Pass)** - Clean up schemas not referenced by remaining paths
4. **Create Profile Schemas** - Generate `_readable` and `_writable` schema variants.
   Each path's resource is read from its GET response before step 1 removes any
   operation, so the POST and PUT of a write-only resource are still rewritten.
5. **Remove Base Schemas** - Remove original schemas that now have suffixed versions
6. **Remove Unused Schemas (Final Pass)** - Final cleanup after profile schema creation
7. **Remove Unused Tags** - Clean up tags not referenced by remaining paths

### 13.3 Schema Suffix Rules

#### 13.3.1 Suffix Application

- **GET operations**: Use `_readable` suffix for response schemas
- **POST/PUT operations**: Use `_writable` suffix for request body schemas
- **DELETE operations**: Part of Write profiles; filtered out from Read profiles

#### 13.3.2 Double-Suffix Prevention

**Critical Rule**: Never apply a suffix to a schema name that already ends with
`_readable` or `_writable`. This prevents creating malformed schemas like
`EdFi_School_readable_readable`.

**Implementation**: Before adding a suffix, check:

```
if schemaName.endsWith("_readable") OR schemaName.endsWith("_writable")
    skip suffix application
```

#### 13.3.3 Recursive Suffix Application

When creating a suffixed schema (e.g., `EdFi_Student_readable`):

1. Clone the base schema
2. Apply property filtering (if root resource)
3. Recursively create suffixed versions for all nested schema references
4. Update all `$ref` values in the clone to point to suffixed versions
5. **Important**: Do NOT apply property filtering to nested/referenced schemas

### 13.4 Content Type Transformation

#### 13.4.1 Format

Profile-specific content types follow this pattern:

```
application/vnd.ed-fi.{resource}.{profile}.{usage}+json
```

Where:

- `{resource}` = lowercase singular resource name (e.g., `student`)
- `{profile}` = lowercase profile name (e.g., `exclude-birthdate`)
- `{usage}` = `readable` or `writable`

#### 13.4.2 Operation Updates

**For GET operations (Response)**:

- Original: `responses[*].content["application/json"]`
- Becomes: `responses[*].content["application/vnd.ed-fi.student.profilename.readable+json"]`
- Schema `$ref` updated to use `_readable` suffix

**For POST/PUT operations (Request)**:

- Original: `requestBody.content["application/json"]`
- Becomes: `requestBody.content["application/vnd.ed-fi.student.profilename.writable+json"]`
- Schema `$ref` updated to use `_writable` suffix

### 13.5 Readable Schema Rules

Readable schemas are used for GET response payloads and must include server-generated
and identity fields while respecting profile filtering rules.

#### 13.5.1 Always-Included Properties

The following properties are **always included** in readable schemas regardless of
profile filtering rules:

- `id` - Server-generated surrogate key
- `link` - Self-reference link
- `_etag` - Concurrency token
- `_lastModifiedDate` - Last modification timestamp
- Top-level members of the resource's identity, such as School's `schoolId`,
  which the request and response pipelines also keep
- Properties ending with `Reference` - Resource references, with the one
  exception below
- Properties ending with `UniqueId` - Natural key identifiers

The exception is a reference that an `ExcludeOnly` rule lists in an `<Object>`
element and that is not part of the resource's identity, whose top-level
members come from the resource's `identityJsonPaths`. The request and response
pipelines exclude that reference, so the schema removes it from its properties
and `required` array (13.5.2). For example, an `ExcludeOnly` rule that lists
CourseOffering's required `courseReference` in an `<Object>` element removes
it, while `schoolReference` and `sessionReference`, which carry the identity,
stay. The filter looks up the identity by the project segment that starts the
path and the resource name, so the schemas for `/homograph/schools` use the
Homograph `School`'s identity. A reference that another element or mode names is kept. When the
filter has no identity information for the resource, it keeps every reference and every property
ending with `UniqueId`, but no other identity member, such as `schoolId`.

#### 13.5.2 Property Filtering Rules

After preserving required properties, apply `MemberSelection` rules:

**IncludeOnly Mode**:

- Remove any property NOT explicitly listed in the profile's property collection
- Exception: Always-included properties (listed above) are retained

**ExcludeOnly Mode**:

- Remove properties explicitly listed in the profile's property collection
- Remove the objects and collections listed in the profile's `Objects` and
  `Collections`, whatever their own `memberSelection` (7.2, 7.4)
- Exception: Always-included properties cannot be excluded

**IncludeAll Mode**:

- Keep all properties (no filtering applied)

#### 13.5.3 Objects, Collections and Extensions

The schema filter works on the resource's top-level properties. Objects and
collections listed in `Objects` and `Collections` follow the parent
`memberSelection`:

- Under `IncludeOnly`, a listed object or collection is kept.
- Under `ExcludeOnly`, a listed object or collection is removed (13.5.2).
- Under `IncludeAll`, every object and collection is kept.

The `_ext` property is kept or removed as a whole; the schema does not add or
remove individual extension namespaces. Under `IncludeOnly`, `_ext` is kept
when the profile has any `Extensions` rule and removed otherwise. Under
`ExcludeOnly` and `IncludeAll`, `_ext` is kept, including the schema of an
extension that an `ExcludeOnly` rule lists, although such an extension is
excluded at runtime (7.5).

#### 13.5.4 Required Array Updates

After removing filtered properties:

1. Locate the schema's `required` array
2. Remove any property names that were filtered out
3. Preserve the order of remaining required properties

### 13.6 Writable Schema Rules

Writable schemas are used for POST/PUT request payloads and must exclude
server-generated fields while including natural identity properties.

#### 13.6.1 Always-Excluded Properties

The following properties are **always excluded** from writable schemas:

- `id` - Server-generated surrogate key (not client-provided)
- `_etag` - Server-managed concurrency token
- `_lastModifiedDate` - Server-managed timestamp
- `link` - Server-generated self-reference

#### 13.6.2 Always-Included Properties

The following properties are **always included** for identity purposes:

- Top-level members of the resource's identity, such as School's `schoolId`
  (13.5.1)
- Properties ending with `Reference` - Required for referential integrity,
  except a reference outside the resource's identity that an `ExcludeOnly`
  rule lists in an `<Object>` element (13.5.1)
- Properties ending with `UniqueId` - Natural key identifiers

#### 13.6.3 Property Filtering Rules

After applying always-excluded/included rules, apply `MemberSelection` rules:

**IncludeOnly Mode**:

- Remove any property NOT explicitly listed in the profile's property collection
- Exception: Always-included identity properties are retained

**ExcludeOnly Mode**:

- Remove properties explicitly listed in the profile's property collection
- Remove the objects and collections listed in the profile's `Objects` and
  `Collections`, whatever their own `memberSelection` (7.2, 7.4)
- Exception: Identity properties cannot be excluded

**IncludeAll Mode**:

- Include all properties (except always-excluded fields)

#### 13.6.4 Objects, Collections and Extensions

Same rules as readable schemas (13.5.3) for objects, collections and the `_ext`
property.

#### 13.6.5 Required Array Updates

Same process as readable schemas - update to reflect filtered properties.

### 13.7 Nested Schema References

When a schema contains references to other schemas (e.g., nested objects,
collections, or inline arrays), all referenced schemas must also be created
with matching suffixes.

#### 13.7.1 Reference Discovery

The transformation recursively discovers all `$ref` values:

- Direct property references: `"$ref": "#/components/schemas/EdFi_Address"`
- Array item references: `"items": { "$ref": "#/components/schemas/..." }`
- Nested object references at any depth

#### 13.7.2 Recursive Schema Creation

For each discovered reference:

1. Extract the schema name from the `$ref` path
2. Skip if schema name already has a profile suffix
3. Create a suffixed version of the referenced schema
4. **Do NOT** apply property filtering (only applies to root resource schemas)
5. Recursively process any nested references within that schema
6. Update the `$ref` value to point to the suffixed version

#### 13.7.3 Deduplication

Track created schemas in a `HashSet<string>` to avoid recreating schemas
that have already been processed.

### 13.8 Schema Cleanup

#### 13.8.1 Remove Base Schemas

After creating all suffixed schemas, remove the original base schemas if they
have suffixed versions:

- If `EdFi_Student_readable` or `EdFi_Student_writable` exists
- Remove `EdFi_Student` from the components/schemas collection

This ensures clients only see the profile-specific schemas.

#### 13.8.2 Remove Unreferenced Schemas

Perform two passes of unreferenced schema removal:

**Pass 1** (after path filtering):

- Remove schemas not referenced by any remaining path operation
- Keep transitively referenced schemas (e.g., schemas referenced by kept schemas)

**Pass 2** (after profile schema creation):

- Final cleanup to remove any schemas orphaned by the transformation process
- Use graph traversal starting from path operations to identify kept schemas

### 13.9 Path and Operation Filtering

#### 13.9.1 Path Removal

Remove entire paths (endpoints) if:

- The resource is not included in the profile's resource collection
- Example: If profile only covers `Student`, remove `/schools`, `/programs`, etc.

#### 13.9.2 Operation Removal

For paths that ARE included in the profile, remove individual operations based
on content type support:

**Remove GET operation if**:

- Profile resource has no `ReadContentType` definition
- Indicates the resource is write-only in this profile

**Remove POST operation if**:

- Profile resource has no `WriteContentType` definition
- Indicates the resource is read-only in this profile

**Remove PUT operation if**:

- Profile resource has no `WriteContentType` definition
- Same rule as POST - writable content type covers both

**DELETE operations**:

- Never removed based on profile rules
- Profiles do not apply to DELETE operations

### 13.10 Example Transformation

#### 13.10.1 Base Schema (Before)

```json
{
  "EdFi_Student": {
    "type": "object",
    "properties": {
      "id": { "type": "string" },
      "studentUniqueId": { "type": "string" },
      "firstName": { "type": "string" },
      "lastName": { "type": "string" },
      "birthDate": { "type": "string", "format": "date" },
      "_etag": { "type": "string" }
    },
    "required": ["studentUniqueId", "firstName", "lastName"]
  }
}
```

#### 13.10.2 Profile Definition

```xml
<Profile name="ExcludeBirthDate">
  <Resource name="Student">
    <ReadContentType memberSelection="ExcludeOnly">
      <Property name="birthDate"/>
    </ReadContentType>
    <WriteContentType memberSelection="ExcludeOnly">
      <Property name="birthDate"/>
    </WriteContentType>
  </Resource>
</Profile>
```

#### 13.10.3 Readable Schema (After)

```json
{
  "EdFi_Student_readable": {
    "type": "object",
    "properties": {
      "id": { "type": "string" },
      "studentUniqueId": { "type": "string" },
      "firstName": { "type": "string" },
      "lastName": { "type": "string" },
      "_etag": { "type": "string" }
      // birthDate removed (ExcludeOnly)
      // id, _etag retained (always-included)
    },
    "required": ["studentUniqueId", "firstName", "lastName"]
  }
}
```

#### 13.10.4 Writable Schema (After)

```json
{
  "EdFi_Student_writable": {
    "type": "object",
    "properties": {
      "studentUniqueId": { "type": "string" },
      "firstName": { "type": "string" },
      "lastName": { "type": "string" }
      // birthDate removed (ExcludeOnly)
      // id, _etag excluded (always-excluded from writable)
    },
    "required": ["studentUniqueId", "firstName", "lastName"]
  }
}
```

### 13.11 OpenAPI Info Section

The transformed OpenAPI document must update the `info` section:

**Title**:

```json
{
  "info": {
    "title": "{ProfileName} Resources",
    "description": "Profile-filtered API for {ProfileName}. Based on: {OriginalTitle}"
  }
}
```

**Servers Array**:

- Preserve the `servers` array from the base specification
- Update with appropriate base URLs for the deployment
