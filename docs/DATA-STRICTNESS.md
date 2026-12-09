# Data strictness

Ed-Fi recommends treating property names as case-sensitive in `POST` and `PUT`
request bodies and requires schema spelling in `GET` responses. DMS makes an
exception to the write recommendation by accepting mixed-case property names
on resource and descriptor `POST` and `PUT` requests. Clients targeting multiple
Ed-Fi API implementations should send property names exactly as spelled in the
published schema. [Ed-Fi Data Strictness guideline](https://docs.ed-fi.org/reference/data-exchange/api-guidelines/design-and-implementation-guidelines/api-design-guidelines/rest-api-conventions/data-strictness/#case-sensitivity)

## Property names on resource and descriptor writes

On every deployment, resource and descriptor `POST` and `PUT` requests accept
schema property names in any letter case. This applies to required and optional
properties, including members of references and collection items. A subsequent
`GET` uses the spelling from the schema. Each property's value follows its own
validation and storage rules.

Extension names follow the same rule at the root and in collection items. For
example, with the Sample extension installed, the API recognizes
`ADDRESSES[0]._EXT.SAMPLE.ONBUSROUTE` in a contact request as
`addresses[0]._ext.sample.onBusRoute`.

At startup, DMS rejects the effective schema if extension merging leaves two
properties in the same object that differ only by case, such as `_Ext` and
`_ext`, or if a custom root property such as `ID` conflicts with the reserved
`id`. Use the project, resource, object path (`$` for the root), and both
names in the startup diagnostic to locate the conflict in your custom schema.
Before upgrading, correct the extension container spelling to `_ext` or give
the conflicting custom property a name that is distinct regardless of case.

### Write and read examples

To create a school, send this body to `POST /ed-fi/schools`.

```json
{
  "schoolId": 1732016,
  "nameOfInstitution": "North High School",
  "SHORTNAMEOFINSTITUTION": "North High",
  "educationOrganizationCategories": [
    {
      "educationOrganizationCategoryDescriptor": "uri://ed-fi.org/EducationOrganizationCategoryDescriptor#School"
    }
  ],
  "GRADELEVELS": [
    { "GradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade" }
  ]
}
```

For a new school, the API returns **201 Created**. A `GET` at the returned
`Location` includes both the optional short name and the required grade levels
with their schema spelling.

```json
{
  "shortNameOfInstitution": "North High",
  "gradeLevels": [
    { "gradeLevelDescriptor": "uri://ed-fi.org/GradeLevelDescriptor#Ninth grade" }
  ]
}
```

A `PUT` to an existing school's URL can likewise include
`"SHORTNAMEOFINSTITUTION": "South High"` in the full school body. A successful
update returns **204 No Content**. The next `GET` includes
`"shortNameOfInstitution": "South High"`.

A descriptor write follows the same pattern. For example, a school type
descriptor accepts `SHORTDESCRIPTION` on creation and update. After either
write, `GET` returns the value under `shortDescription`.

### Duplicate properties

Use each property name only once per JSON object. Repeating it exactly or with
different casing returns **400 Bad Request**, even for an unknown property.
For example, `{"schoolId":1,"SchoolId":2}` produces a `validationErrors` entry
at `$.SchoolId`. The path identifies the first repeat, using the submitted
spelling of the second occurrence and its parents, including any array index.
Separate objects, including separate collection items, can each use the same key.

## Related request-body behaviors

The rules below also apply when validating `POST` and `PUT` bodies. They are
largely carried over from the Ed-Fi ODS/API and are described here for
completeness.

### Unexpected properties are dropped

The API drops a property if its name has no match at that position in the
schema. An otherwise valid write succeeds, and subsequent `GET` responses
omit the unknown property.

> [!NOTE]
> The API reserves the root `id` in every casing. On `POST`, including it
> returns **HTTP 400**, even if its value is `null`.
> On `PUT`, the URL ID selects the record. The body may omit `id`, set it to
> `null`, or supply any GUID string accepted by `Guid.TryParse`, including the
> empty GUID. Even if `Id` contains another record's valid GUID, a successful
> `PUT` returns **204 No Content** and updates only the URL target.
> Sending `"Id": "bad"` returns **HTTP 400** with a validation error at `$.id`.
> The same error applies to an empty string, any other malformed GUID string,
> or a JSON number, boolean, object, or array. The API checks the ID before
> type coercion.

### Null values are dropped

A property explicitly set to `null` is removed from the request. For an
**optional** property this is silent. For a **required** property, dropping the
`null` leaves the property missing, which fails validation with **HTTP 400**.
PUT's `id` is an exception: an omitted or null `id` is populated from the URL
before this rule runs, so clients do not need to supply it.

### Empty arrays are dropped

A **top-level** array submitted as `[]` — or one containing only empty objects —
is removed from the request before it is stored. For an **optional** collection
this is silent. For a **required** collection, dropping the empty array leaves the
property missing, which fails validation with **HTTP 400**. An empty array nested
inside another collection's elements is not pruned.

### Leading and trailing whitespace

How leading and trailing whitespace is handled depends on the property:

- **Descriptor `codeValue` and `shortDescription`.** Leading and trailing
  whitespace is trimmed before the value is stored.
- **Pattern-constrained strings.** Some string properties — notably
  identifier-type fields such as `weekIdentifier` — are defined in the resource's
  OpenAPI specification with a pattern that disallows leading and trailing
  whitespace. A value submitted with such whitespace is **rejected with HTTP 400**
  (a `cannot contain leading or trailing spaces` validation error); it is neither
  trimmed nor stored.
- **All other string values.** The value is stored as submitted, with any leading
  or trailing whitespace preserved. Whether the property is required or optional
  does not change this — only the property's pattern does.

### Type coercion

Values are coerced to the type defined by the resource when the conversion is
schema-guided and unambiguous:

- **Booleans.** The strings `"true"` and `"false"` (any letter casing) are
  accepted and stored as booleans. Numeric aliases `1`, `0`, `"1"`, and `"0"`
  are accepted for schema boolean fields and stored as booleans. Other numeric
  boolean aliases, such as `2` and `"2"`, are rejected.
- **Numbers and decimals.** Numeric strings such as `"100"` or `"3.14"` are
  accepted and stored as numbers.

If a value cannot be converted to the expected type, the request fails
validation with **HTTP 400**.

> [!NOTE]
> Type coercion is enabled by default but can be disabled by the
> `BypassTypeCoercion` configuration setting (see
> [Configuration](./CONFIGURATION.md)). When it is disabled, request values must
> already match the JSON Schema type. For example, `"true"` submitted for a
> boolean field, `"100"` submitted for a numeric field, or `1` submitted for a
> boolean field is rejected with **HTTP 400** rather than being converted.

### Date and date-time normalization

How a value is normalized depends on whether the field is a **date** (`format:
date`, such as `birthDate`) or a **date-time** (`format: date-time`).

**Date fields.** The only normalization is converting slash-separated dates to
the dashed ISO-8601 form. The stored value uses the form `yyyy-MM-dd` — no time,
time zone, or `Z` is added. For example, `5/1/2009` is stored as `2009-05-01`,
and `2009-05-01` is stored unchanged.

**Date-time fields.** Values are normalized to UTC and stored in the form
`yyyy-MM-ddTHH:mm:ssZ`:

- A value without a time zone is treated as UTC.
- A value with a time zone or offset is converted to UTC.
- A 12-hour time with `AM`/`PM` is accepted and converted to 24-hour UTC.
- A value supplied without a time is accepted; the time defaults to midnight.
- Slash-separated dates (for example `9/28/2021`) are converted to the dashed
  ISO-8601 form.

For example, `2021-09-28 2:15:30 PM` is stored as `2021-09-28T14:15:30Z`, and a
bare `2021-09-28` is stored as `2021-09-28T00:00:00Z`.

> [!NOTE]
> Slash-separated dates accept both month-first (`M/d/yyyy`) and day-first
> (`d/M/yyyy`) forms, with month-first taking precedence — so an ambiguous value
> such as `5/6/2009` is read as May 6. To avoid ambiguity, submit dates in
> ISO-8601 (`yyyy-MM-dd`) form.

## Case sensitivity by API element

| Element | Case-sensitive? |
| --- | --- |
| Resource and descriptor `POST` and `PUT` body property names, including nested and extension names | No |
| Identity JSON body property names when checking for duplicates | Yes |
| Resource endpoint names in the URL path | No |
| Query parameter names | No |
| Reserved query parameters (`limit`, `offset`, `totalCount`, `pageToken`, `pageSize`, `minChangeVersion`, `maxChangeVersion`, and `number` on `/partitions`) | No |
| Descriptor URI values | No |

For example, `GET /ed-fi/SCHOOLS?LiMiT=2` is equivalent to
`GET /ed-fi/schools?limit=2`, and a descriptor value such as
`uri://ed-fi.org/GradeLevelDescriptor#Ninth grade` is matched regardless of
casing.

> [!NOTE]
> Case-insensitive matching of query **values** (the data being filtered on) is
> not part of this contract and should not be assumed.

## Query filter values longer than the field's maxLength

A string query filter whose value is longer than the `maxLength` that the
resource schema declares for that field is rejected with `400 Bad Request`,
reported in `validationErrors` under the field's document path in the same way
as a filter value of the wrong type, and the query is not run. The length is
measured on the value as supplied, with no trimming, and counted in Unicode
text elements, the same unit request-body `maxLength` validation uses. A value
at the bound is accepted, and trailing spaces count toward the length. Fields
that declare no `maxLength` are not bounded.

On SQL Server, a string filter is also rejected with the same `400 Bad Request`
when it is wider than the column it is compared against, measured in UTF-16
code units, even if it is within the field's `maxLength`. SQL Server string
columns count UTF-16 code units, so a character outside the Basic Multilingual
Plane, such as an emoji, takes two. For example, three emoji pass a `maxLength`
of 3 but do not fit a three-character SQL Server column. The width is the
column's mapped length for a resource property, and the descriptor table's
column length for a descriptor endpoint's `namespace`, `codeValue`,
`shortDescription` or `description`. A descriptor reference filter, such as
`schoolTypeDescriptor` on `/schools`, is not checked against a column width:
the query compares the resolved descriptor ID, and the descriptor lookup
accepts URIs wider than any stored one because the SQL Server identity
collation can treat them as aliases of a stored descriptor (see
[natural-key resolution](../reference/design/backend-redesign/design-docs/natural-key-resolution.md)).
This check applies only to SQL Server; PostgreSQL validation and binding are
unchanged.

> [!NOTE]
> This differs from the Ed-Fi ODS/API, which does not reject filter values by
> length: an over-long value is passed to the query, and the result depends on
> the database's comparison rules. This is derived from the ODS/API source at
> commit `ef17fff8a214b2fb52ad201fc333c74e513619f2`, not observed from a running ODS/API:
> [`DataManagementControllerBase.GetAll`](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/ef17fff8a214b2fb52ad201fc333c74e513619f2/Application/EdFi.Ods.Api/Controllers/DataManagementControllerBase.cs#L157-L200)
> validates only the paging parameters, the generated
> [`GetByExample` request types](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/ef17fff8a214b2fb52ad201fc333c74e513619f2/Utilities/CodeGeneration/EdFi.Ods.CodeGen/Mustache/Requests.mustache#L16-L21)
> declare no length constraints, and
> [`SpecificationAggregateQueryCriteriaApplicator`](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/ef17fff8a214b2fb52ad201fc333c74e513619f2/Application/EdFi.Ods.Common/Providers/Queries/Criteria/SpecificationAggregateQueryCriteriaApplicator.cs#L62-L107)
> adds each filter to the query.

## References

- Ed-Fi API guideline:
  [Data Strictness](https://docs.ed-fi.org/reference/data-exchange/api-guidelines/design-and-implementation-guidelines/api-design-guidelines/rest-api-conventions/data-strictness/)
- The resource OpenAPI specification published by the API (via its
  Discovery/metadata endpoints), which defines the exact property names and
  casing for every resource.
