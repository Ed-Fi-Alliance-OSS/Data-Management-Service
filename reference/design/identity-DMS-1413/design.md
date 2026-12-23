---
jira: DMS-1413
jira_url: https://edfi.atlassian.net/browse/DMS-1413
parent: DMS-1412
---

# Identity Management Design

## Status

Draft design output of spike `DMS-1413`.
This document is design-only: it defines the target shape and the story breakdown.
It does not implement the API, create the contract package, register plugin contracts, or edit Jira.

The design intentionally uses the plugin architecture from `reference/design/plugins-DMS-1462/`.
That architecture is designed but not implemented at the time of this spike, so deploy-time plugin replacement is assigned only to a downstream story that depends on the plugin registry and loader stories.

## Goals and Non-Goals

### Goals

1. Expose the five Ed-Fi Identities API operations under `/identity/v2` when the feature is enabled.
2. Keep the feature off by default and omit both routes and identity metadata when disabled.
3. Let an implementer-provided plugin service the identity operations through a public, versioned contract.
4. Let DMS broker requests and responses without interpreting identity semantics, match scores, or custom person fields.
5. Support synchronous `200` responses and asynchronous `202` responses with a `Location` header and later results polling.
6. Publish OpenAPI and Discovery entries only when the feature is enabled.
7. Confine each request to the tenant in its own URL, without reintroducing datastore authorization.
8. Break the work into stories that respect the current plugin-foundation dependency graph.

### Non-Goals

- No concrete identity-system integration and no DMS-shipped identity backend.
- No person matching, scoring, or UniqueId issuance logic in DMS.
- No validation of UniqueIds on person-resource writes. DMS-1414 owns documentation and a worked example through `IResourceValidator`, dependent on custom validation; it does not promise a new DMS validation implementation.
- No Model 2 work. DMS already supports clients supplying their own UniqueIds without validation.
- No plugin-contributed HTTP routes for identity. DMS owns the HTTP surface.
- No ApiSchema-generated OpenAPI for this surface.
- No profile scoping and no request-body validation below duplicate-property rejection and top-level shape checks.
- No response-payload schema validation beyond required-value presence.
- No datastore authorization, datastore resolution, or route-qualifier matching for identity calls.
- No change to fatal startup phases, readiness, or partial service availability. Request-time independence applies only to a successfully initialized, running host.

## Evidence Base

The target surface is shaped by the DMS-1413 Jira ticket, ODS/API 7.3 identity behavior, existing DMS fixed-route and Core-pipeline patterns, and the DMS-1462 plugin design.

Important DMS source facts:

- `ApiService.GetCommonInitialSteps()` composes request logging, exception logging, tenant syntax validation, JWT authentication, and datastore resolution. Identity reuses the first four and deliberately omits datastore resolution.
- `TenantValidationMiddleware` checks tenant presence, length, and `^[a-zA-Z0-9_-]+$`; it does not check tenant existence.
- `TenantValidator.ValidateTenantAsync` checks tenant existence by consulting `IDataStoreProvider.TenantExists` and reloading data stores from Configuration Service on cache miss. Its `catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)` clause is unreachable twice over: `LoadDataStores` converts every `HttpRequestException` to an `InvalidOperationException` before it can propagate, and the only `HttpRequestException` Core throws for a Configuration Service error is built with the message-only constructor, so `StatusCode` is null regardless.
- The tenant data-store load decrypts each data store's primary connection string, and an undecryptable primary fails the whole tenant load, so datastore configuration faults are entangled with tenant existence on that path.
- `Program.cs` runs datastore loading, ApiSchema initialization, and backend mapping initialization as fatal startup phases before configuring endpoints. Omitting those dependencies from the identity request pipeline cannot bypass host startup.
- `IDataStoreProvider.LoadTenants()` already provides a tenant-only lookup: it fetches names from the Configuration Service `v3/tenants/` endpoint, sends no `Tenant` header, reads no data store, and decrypts nothing. CMS exempts `/v3/tenants` from tenant-header resolution, so the `400`-for-unknown-tenant behavior of the header path does not apply to it.
- `FetchTenants` returns an empty list without throwing when the tenants response deserializes to null, so an empty result is not by itself proof that a tenant is absent.
- The frontend and Core request logging middlewares both place the resolved request path into a structured `Path` property and into their rendered completion and failure messages. `LoggingSanitizer` neutralizes injection characters and does not redact identifiers.
- `docs/LOGGING.md` defines `Path` as a collector-contract property, so redaction has to keep it a sanitized path rather than removing or renaming it.
- The app configures only `MaxRequestBodySize` on Kestrel, leaving `MaxRequestLineSize` at the 8,192-byte default, which bounds the whole request line and therefore the async poll URL.
- The CORS policy allows the Swagger UI origin with `AllowAnyHeader()` and `AllowAnyMethod()` and declares no exposed response headers; `AllowAnyHeader` governs request headers only.
- `FailureResponse.CreateBaseJsonObject` serializes a `Dictionary<string, string[]>` onto `validationErrors` and a `string[]` onto `errors`, and `DocumentValidator` builds its keys as `"$." + propertyName`, so DMS's established path syntax is JSONPath.
- Every `studentUniqueId`, `staffUniqueId`, and `contactUniqueId` declares `"maxLength": 32` in the checked-in core DS 5.2 authoritative schema and in the shipped TPDM and sample extension schemas. The limit belongs to the Data Standard, not to DMS.
- Existing resource authorization obtains claim sets by calling `IClaimSetProvider.GetAllClaimSets(requestInfo.FrontendRequest.Tenant)`, and the CMS-backed claim-set provider sends that tenant as a Configuration Service `Tenant` header. Identity service-claim authorization therefore must not run before DMS has established that the tenant exists.
- Before DMS-1732, `AspNetCoreFrontend.ExtractJsonBodyFrom` parsed request bodies and recorded duplicate-property paths. Core then reported parse errors and duplicates. For the current parsing order, see the [DMS-1732 update under Authorization](#dms-1732-identity-body-parsing).
- `JwtValidationService.ValidateAndExtractClientAuthorizationsAsync` takes no tenant, and `JwtAuthenticationOptions` declares a single `Authority` and `Audience`, so one issuer serves every tenant and a token carries no tenant binding.
- `ResolveDataStoreMiddleware` resolves each token-supplied `DataStoreIds` entry through the tenant-scoped `IDataStoreProvider.GetById(id, tenant)`, which is what incidentally prevents cross-tenant use of a token on resource routes. Identity omits this middleware, so it must bind the client to the tenant explicitly.
- `ConfigurationServiceApplicationProvider.GetApplicationByClientIdAsync` sends the tenant as a per-request header and returns `NotFound` for a client absent from that tenant and `Unavailable` for a Configuration Service failure; `ApplicationContextRequirementMiddleware` maps those to `401` and `503`.
- `ResourceActionAuthorizationMiddleware` validates the matched action's authorization-strategy list and fails closed on an empty one, so action membership alone is not the authorization decision elsewhere in DMS.
- `IApiService` is registered as a singleton, and existing pipeline steps resolve per-request dependencies through `RequestInfo.ScopedServiceProvider` rather than through the `ApiService` constructor.
- `ValidateContentTypeMiddleware` currently accepts baseline JSON and Ed-Fi profile media types. Identity needs baseline JSON only.
- `CoreExceptionLoggingMiddleware` rethrows `OperationCanceledException` only when `RequestInfo.RequestCancellationToken` is cancelled. The identity provider-call boundary must rethrow cancelled provider calls and map un-cancelled provider exceptions to `502`.
- `src/dms/Dockerfile` has explicit project copy lists and uses `dotnet restore --locked-mode`; any new project referenced by DMS must be added to both copy lists and carry a lock file.

Important DMS-1462 plugin facts:

- A plugin is delivered as a directory under the configured plugin root and allowlisted by name.
- Plugins contribute services through `EdFiApiPlugin.ContributeServices`.
- Extension contracts are declared in a host registry.
- The identity service is a replace-cardinality contract: the host default plus one plugin replacement is allowed; two replacing plugins are fatal.
- Contract assembly names are derived from the registry as assembly names, not package IDs.
- Plugin-contributed HTTP routes are deferred; DMS owns identity routes.

## API Surface

The base route is `/identity/v2`.
The same fixed-route prefix rules used by `changeQueries` apply, so multitenancy and configured route qualifiers appear before `/identity/v2` when enabled.

| Method | Route | Purpose |
| --- | --- | --- |
| `POST` | `/identity/v2/identities` | Request creation of a new unique id |
| `GET` | `/identity/v2/identities/{id}` | Retrieve one person record by unique id |
| `POST` | `/identity/v2/identities/find` | Retrieve multiple person records by unique id |
| `POST` | `/identity/v2/identities/search` | Search for existing unique ids or candidate matches |
| `GET` | `/identity/v2/identities/results/{id}` | Poll an asynchronous find/search result |

Routing must assert two adjacent cases:

- `GET /identity/v2/identities/results` is `GetByIdAsync("results")`.
- `GET /identity/v2/identities/results/{token}` is `ResultsAsync(token)`.

The design makes no claim about unique ids containing `/`.
They are single route-segment values here, as in ODS.

## Contract Package

Story 01 creates `src/dms/core/EdFi.DataManagementService.Identity/`, packaged as `EdFi.Api.Identity`.
The namespace is `EdFi.DataManagementService.Identity`, following the custom-validation contract precedent.
The package is public API and is additive-only after publication.
Because this is a plugin-facing contract assembly, the project declares its own `Version`, `AssemblyVersion`, and `FileVersion`, initially `1.0.0`, independent of the DMS release version.
Story 01 owns the package assertion proving the nupkg's contained assembly version equals the identity contract package version.
The plugin-registration story owns the runtime image assertion after DMS-1499, proving the DMS image also carries `EdFi.DataManagementService.Identity.dll` at that same contract assembly version.
The deploy-time replacement story cannot land until the DMS-1462 Docker-lane removal of global `/p:AssemblyVersion` and `/p:FileVersion` stamping is present, because command-line global properties override a contract project's declared version.

The contract project declares its own DTOs and result types so the public package does not depend on DMS internal Core models.
It carries XML documentation because third-party implementers must be able to implement against the package without reading DMS source.

Recommended public surface:

```csharp
[Flags]
public enum IdentityCapabilities
{
    None = 0,
    Create = 1,
    GetById = 2,
    Find = 4,
    Search = 8,
    Results = 16,
}

public enum IdentityResultStatus
{
    Success,
    Incomplete,
    InvalidProperties,
    NotFound,
    JobFailed,
}

public sealed record IdentityError
{
    public required string Message { get; init; }
    public string? Path { get; init; }
}

public sealed record IdentityRequestContext
{
    public string? Tenant { get; init; }
    public IReadOnlyDictionary<string, string> RouteQualifiers { get; init; } = new Dictionary<string, string>();
    public required string ClientId { get; init; }
    public required string TraceId { get; init; }
}

public sealed record IdentityResult
{
    public required IdentityResultStatus Status { get; init; }
    public JsonNode? Payload { get; init; }
    public IReadOnlyList<IdentityError> Errors { get; init; } = [];
}

public sealed record IdentityAsyncResult
{
    public required IdentityResultStatus Status { get; init; }
    public JsonNode? Payload { get; init; }
    public string? RequestToken { get; init; }
    public IReadOnlyList<IdentityError> Errors { get; init; } = [];
}

public interface IIdentityService
{
    IdentityCapabilities Capabilities { get; }

    Task<IdentityResult> CreateAsync(
        JsonObject request,
        IdentityRequestContext context,
        CancellationToken cancellationToken
    );

    Task<IdentityResult> GetByIdAsync(
        string uniqueId,
        IdentityRequestContext context,
        CancellationToken cancellationToken
    );

    Task<IdentityAsyncResult> FindAsync(
        IReadOnlyList<string> uniqueIds,
        IdentityRequestContext context,
        CancellationToken cancellationToken
    );

    Task<IdentityAsyncResult> SearchAsync(
        IReadOnlyList<JsonObject> requests,
        IdentityRequestContext context,
        CancellationToken cancellationToken
    );

    Task<IdentityResult> ResultsAsync(
        string requestToken,
        IdentityRequestContext context,
        CancellationToken cancellationToken
    );
}
```

`IdentityResult` has no request-token member.
Only find and search can return `IdentityAsyncResult`, so tokens are impossible from create, get-by-id, and results.
`FindAsync` and `SearchAsync` may return `Success`, `InvalidProperties`, or `NotFound`; `Incomplete` is valid only from `ResultsAsync`.
`JobFailed` is also valid only from `ResultsAsync`: it reports a definitively failed accepted job, not a failure to retrieve the job's state. It requires no payload, and DMS ignores any supplied payload or errors, emitting the fixed sanitized terminal problem defined below.
If a provider returns `Incomplete` or `JobFailed` from any operation other than `ResultsAsync`, DMS treats it as provider contract misuse.
A `RequestToken` is meaningful only on `Success`; DMS ignores any token returned alongside `InvalidProperties` or `NotFound`. Returning `JobFailed` from find/search is misuse regardless of any token.
`IdentityError` entries are projected only for `InvalidProperties`.
Failures of an operation call to obtain an answer are signaled by throwing; DMS logs the exception and returns a sanitized identity-upstream-failure problem without provider error details in the client response. A known terminal job failure is an answer and uses `JobFailed` instead.

`ClientId` is the authenticated client's `client_id`, taken from `ClientAuthorizations.ClientId`.
It is required rather than nullable because every identity operation is authenticated, so there is no request shape in which it is absent.
It is stable across token refresh, unlike the token's `jti`, which makes it usable as a job-ownership key.
`TraceId` is a per-request correlation value and is not an ownership key, a cache key, or an idempotency key.

`IdentityCapabilities` is deployment-wide in the first contract.
Its getter must be inexpensive, perform no I/O, and return a stable value across requests and instances of the registration for the configured deployment. An upstream outage does not change capabilities. DMS reads the getter once per request after activation and uses that captured value for the requested-operation gate and the results-capability invariant; configuration changes requiring a different capability set take effect on restart.
Per-tenant or per-route-qualifier namespace access is governed by the mandatory provider policy below; unknown or unauthorized namespaces return `NotFound`. `InvalidProperties` diagnoses invalid request data, not missing namespace permission.
A later context-aware capability method must be added either as a default interface member or in a new interface/package versioning path; adding a required member to the published plugin-implemented interface is a breaking change.

### Context Equality

Namespace mapping and async job ownership use the following v1 equivalence rules. These are explicit identity contract choices, consistent with DMS route matching; the identity pipeline does not inherit datastore authorization or select a datastore to establish them.

| Context component | Equality rule |
| --- | --- |
| `Tenant` | `StringComparer.OrdinalIgnoreCase` for names; null denotes single-tenant mode and equals only null, not an empty string or a named tenant |
| Route qualifier names | `StringComparer.OrdinalIgnoreCase`; equivalent names represent one key |
| Route qualifier values | `StringComparer.OrdinalIgnoreCase`; no trimming or additional Unicode normalization |
| Qualifier dictionary | Same set of names and corresponding equivalent values, independent of enumeration/insertion order; a missing qualifier is different from a present qualifier |
| `ClientId` | `StringComparer.Ordinal`, case-sensitive and unchanged from the authenticated claim |

DMS preserves tenant and qualifier spelling in `IdentityRequestContext`; providers must apply these equality rules rather than raw tuple/string equality or the comparer of an arbitrary supplied dictionary. DMS constructs the qualifier map with case-insensitive keys and rejects configuration containing qualifier names that collide under that comparer; it must not silently overwrite a qualifier. Provider persistence must preserve the same equivalence, with unambiguous composite-key encoding and no culture-dependent casing. No new public normalization/helper type is required.

Equivalent tenant/qualifier contexts must select the same identity namespace. A provider may deliberately map other, non-equivalent contexts to a shared namespace, but async ownership still checks the complete issuing tenant/qualifier/client context under these rules. `TraceId` is excluded. These rules do not case-fold or rewrite UniqueIds or job tokens; those values retain their own documented semantics, and DMS continues passing them through unchanged.

Tests vary tenant spelling, qualifier-name/value casing, and dictionary order while preserving job ownership and namespace selection. They also distinguish null tenant from a named tenant, missing/extra qualifiers, different qualifier values, and client IDs differing only by case. Case-variant client IDs must be tested at the provider boundary if the token issuer cannot provision such a pair; HTTP tests use valid authorized clients so host rejection does not substitute for provider isolation.

## Request Obligations

Create and search request bodies are JSON objects with the same standard identifying fields, plus any custom fields an implementer supports.
DMS validates duplicate property names and the structural request shape needed to call the provider: object for create, array of strings for find, and array of objects for search.
DMS does not require standard fields, validate their values, or reject custom fields.
The identity provider decides which standard or custom request fields are required for its integration and returns `InvalidProperties` when request data is insufficient.

`IdentityCreateRequest` and `IdentitySearchRequest` have these standard wire properties:

| Property | Requirement |
| --- | --- |
| `LastSurname` | standard nullable string |
| `FirstName` | standard nullable string |
| `MiddleName` | standard nullable string |
| `GenerationCodeSuffix` | standard nullable string |
| `SexType` | standard nullable string |
| `BirthDate` | standard nullable `date-time` string |
| `BirthOrder` | standard nullable integer |
| `BirthLocation` | standard nullable object with `City`, `StateAbbreviation`, `InternationalProvince`, and `Country` nullable string children |

Clients use `null` or omission for unknown request values.
Providers should treat both as unknown unless their own validation requires the field.
Create and search requests do not include `UniqueId` or `Score`.
The find request body remains an array of unique-id strings.
DMS rejects malformed array entries before provider invocation: find arrays may contain only JSON strings, and search arrays may contain only JSON objects.

## Response Obligations

DMS treats provider response payloads as opaque JSON.
That means DMS does not inspect or validate the response shape at runtime; it does not mean the shape is undefined.
The contract and OpenAPI document must describe what the provider must return on each successful operation.

| Operation/status | Required provider payload |
| --- | --- |
| Create `Success` | A JSON string containing the new unique id |
| GetById `Success` | An `IdentityResponse` object |
| Find/Search synchronous `Success` | A complete `IdentitySearchResponse` object with wire `Status: "Complete"` and required `SearchResponses` |
| Results `Success` | An `IdentitySearchResponse` object with wire `Status: "Complete"` |
| Results `Incomplete` | An `IdentitySearchResponse` object with wire `Status: "Incomplete"`. The object itself is still required, so the missing-payload rule below still applies; it simply carries no result data while the request is pending |

`IdentityResponse` is a JSON object with these standard wire properties:

| Property | Requirement |
| --- | --- |
| `UniqueId` | required non-empty string for every returned identity |
| `LastSurname` | required, nullable string |
| `FirstName` | required, nullable string |
| `MiddleName` | required, nullable string |
| `GenerationCodeSuffix` | required, nullable string |
| `SexType` | required, nullable string |
| `BirthDate` | required, nullable `date-time` string |
| `BirthOrder` | required, nullable integer |
| `BirthLocation` | required object with `City`, `StateAbbreviation`, `InternationalProvince`, and `Country` properties, each nullable string |
| `Score` | required, nullable number with `double` format as the confidence indicator; search matches must provide a numeric value from 0 through 100 |

Providers represent unsupported standard attributes as `null`.
If birth-location values are unsupported, `BirthLocation` is still present with its standard child properties set to `null`.
Providers may add custom properties to `IdentityResponse`, `BirthLocation`, and request objects; DMS passes those properties through without inspecting them.

`IdentitySearchResponse` is a JSON object with:

- `Status`: required string, either `Complete` or `Incomplete`;
- `SearchResponses` when `Status` is `Complete`: a required array with one entry per submitted UniqueId or search request, in request order;
- `SearchResponses` when `Status` is `Incomplete`: optional, because no result data exists yet. An incomplete poll may omit the property or send an empty array, matching ODS. Schemas declare `SearchResponses` required only for the complete shape;
- each `SearchResponses` entry has a required `Responses` array;
- find entries contain zero or one `IdentityResponse`;
- search entries contain zero or more `IdentityResponse` values and every returned match has a numeric `Score`.

Synchronous find/search must return the complete shape. Pending work must return `IdentityAsyncResult` with `Success`, a usable `RequestToken`, and no payload; wire `Status: "Incomplete"` is legal only on results polling. OpenAPI defines separate complete and incomplete schemas with single-value `Status` enums: find/search `200` references only the complete schema, while results `200` permits either. Fixture conformance assertions reject an incomplete synchronous payload. DMS still serves a nonconforming non-null payload verbatim; this rule adds no runtime payload inspection.

A find or search request with no matching identity is represented as `Success` with an empty `Responses` array in the corresponding response group, not as provider `NotFound`.
DMS does not inspect that runtime shape, but the contract documentation, OpenAPI examples, and fixture tests must model no-match responses this way.

DMS does not read `Score`, does not enforce a score threshold, and does not inspect person data.
The API-surface and fixture stories prove the schema and examples include the standard identifying attributes, unsupported-as-null semantics, ordered search-response groups, and required search confidence scores.

Provider success with a missing payload is contract misuse and maps to provider-contract-violation `502`.
Provider success with a payload whose shape does not match the documented schema is still served verbatim; that is a provider bug, not a host validation failure.
Operation-call integration failures are represented by exceptions; a definitively failed accepted job is represented by results-only `IdentityResultStatus.JobFailed`, not a new success-payload wire `Status`.
Non-cancelled operation-call exceptions map to identity-upstream-failure `502`; request-time activation/getter failures instead use the provider-configuration `500` defined below. Provider-supplied diagnostic detail belongs in Debug logs, not in the client response.

### UniqueId Issuance Constraints

DMS does not validate UniqueIds on person-resource writes. DMS-1414 covers implementer documentation and a worked example through custom validation, including its limitations.
This design still has to state what makes an issued id usable in those writes later, because the contract is published and additive-only, and a constraint omitted now cannot be added afterwards without breaking implementers.

Two constraints are not obvious from the wire type: length and equality.

**Length.** The issued value has to fit the person resources that will carry it.
The wire type is an unbounded JSON string, so a provider can satisfy every other rule here and still issue ids that no person write can accept.
The obvious default is the trap: a canonical 36-character GUID (`8-4-4-4-12` with hyphens) does not fit the current limit, while the same GUID in 32-character hyphen-free form fits exactly.

The limit is a property of the deployment's ApiSchema, not of this contract, so the contract states the rule and not the number.
An issued UniqueId must fit the `maxLength` the deployment's ApiSchema declares for the person resources that will carry it.
Today that value is **32** everywhere it appears — every `studentUniqueId`, `staffUniqueId`, and `contactUniqueId` in the checked-in core DS 5.2 schema, and in the shipped TPDM and sample extension schemas — so 32 characters is the safe target and implementer documentation states it as such (`src/dms/backend/Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json:539`).
Pinning 32 as a contract constant would be the wrong coupling: `EdFi.Api.Identity` carries its own version, independent of the DMS release version and of the Data Standard, and freezing a data-model constant into an additive-only public artifact would make the contract assert something about a model it does not own.

**Equality.** An issued UniqueId becomes part of a person resource's natural key, and the backend redesign gives the two providers different string-identity equality: SQL Server applies DMS's fixed `SQL_Latin1_General_CP1_CI_AS` identity collation to every column storing an identity value, with `OrdinalIgnoreCase` runtime comparers, while PostgreSQL stays case-sensitive with `Ordinal` comparers.
A provider that treats `ABC` and `abc` as two identities would therefore create two identities that collapse onto one person natural key on SQL Server and remain two on PostgreSQL.

Case-insensitive distinctness is necessary but not sufficient, and this design states the boundary rather than implying a guarantee DMS cannot make.
`OrdinalIgnoreCase` is documented as an in-process *approximation* of that collation, not an emulator of it (`natural-key-resolution.md:776`), and the redesign's accepted residue records linguistic and Unicode equivalences the collation applies beyond case — `ß` equal to `ss`, width-insensitive matches, and code points unknown to the version-80 collation carrying no weight at all, so distinct raw values can be one SQL Server identity (`natural-key-resolution.md:1469-1483`).
Two ids can pass an ordinal case-insensitive uniqueness check and still collide in SQL Server.

The contract therefore defines a repertoire in which the approximation is exact, and refuses to promise cross-engine equivalence outside it.

A provider must issue UniqueIds that are:

- unique within the identity authority's namespace, whose mapping from tenant and route-qualifier contexts the provider must document as described below;
- no longer than the `maxLength` the deployment's ApiSchema declares for person UniqueIds, which is **32 characters** across the current core and shipped extension schemas;
- drawn from the **guaranteed repertoire**: ASCII digits `0`-`9` and ASCII letters `A`-`Z` and `a`-`z`. Within this repertoire the collation applies case folding and nothing else, so `OrdinalIgnoreCase` and `SQL_Latin1_General_CP1_CI_AS` agree exactly and the equality rule below is enforceable as stated. This matches how the schema already describes the field — "a unique alphanumeric code";
- distinct under `OrdinalIgnoreCase` comparison within that namespace, not merely under exact comparison, so the value means the same identity on both backends;
- non-empty and free of leading or trailing whitespace, which DMS does not trim;
- a single URL path segment, because get-by-id carries the value in the route;
- stable for the life of the identity, because person documents already written reference the value as natural-key data.

**Authority and namespace.** The upstream identity system is authoritative; DMS does not impose a deployment-wide authority. A provider may serve one shared registry or independent registries selected by `Tenant` and `RouteQualifiers`. It must document the mapping, use it consistently for create/get/find/search, and ensure one value never denotes different people within the same namespace. Reusing a value in independent namespaces is permitted; the absence of DMS prefixing does not create a global uniqueness requirement.

The operator must ensure namespaces whose identities are written into the same person-resource natural-key domain (the same resource table in the same datastore) are compatible: overlapping values must identify the same person there. Independent databases do not inherently need coordinated identifiers. Combining registries into one domain requires upstream coordination or provider-owned remapping before use. DMS performs no namespace discovery, datastore selection, collision checking, or rewriting on identity requests; this is a deployment integration obligation, not a new contract member or person-write feature.

A provider that issues values outside the guaranteed repertoire is not rejected by DMS — the identity pipeline performs no ApiSchema validation — but it takes on the uniqueness obligation itself, under each backing store's actual equality rather than under `OrdinalIgnoreCase`, and this contract pins no cross-engine equivalence for those values.
Implementer documentation must state that consequence rather than presenting the repertoire as advisory styling.

These remain provider responsibilities.
DMS neither generates nor rewrites the value, and the identity pipeline adds no ApiSchema or relational dependency to enforce them.
This spike assigns no cross-backend person-write E2E implementation to DMS-1414. That ticket's documented example must reflect the custom-validation extension point actually available; store reads and persisted document identity remain gaps recorded by the custom-validation design, not work implicitly supplied by this epic.

## Feature Toggle

Add `AppSettings:EnableIdentityManagement`, default `false`.

When disabled:

- none of the five identity routes are mapped;
- `/metadata/identity/v2/swagger.json` is absent;
- the metadata listing does not include `Other: Identity`;
- the Discovery response has no `identity` URL;
- provider registrations and plugin loading are not controlled by this toggle.

When enabled with only the DMS host default `NoIdentityService`, a host satisfying the normal startup prerequisites starts cleanly and every otherwise authorized operation answers operation-unsupported `404`.

This feature toggle does not replace `Plugins:Allowed`.
An operator still uses the plugin architecture allowlist to load the implementer plugin.

## OpenAPI and Discovery

The identity document is a fixed OpenAPI document served from `/metadata/identity/v2/swagger.json`.
It is listed under `Other: Identity`, matching the ODS grouping.
The Discovery response includes:

```json
{
  "urls": {
    "identity": "{root}{routeQualifierPrefix}/identity/v2/"
  }
}
```

The OpenAPI document is emitted only when `EnableIdentityManagement` is true.
It declares:

- request media types `application/json` and `text/json` for all three POST operations;
- top-level request shapes of object for create, array of string for find, and array of object for search, with the standard identifying fields documented on create/search object schemas;
- response body schemas per operation, with `additionalProperties: true` on request and response objects so custom fields remain legal;
- schemas remain property-for-property and type-for-type compatible with the pinned ODS 7.3.2 identity OpenAPI document, whose identity schemas declare no schema-level `required` arrays and no `nullable` keywords; requiredness and nullability are therefore DMS additions rather than matched dimensions, and every such addition is named in the divergence ledger, as is any other difference;
- client-visible error responses for validation `400`, provider `InvalidProperties` `400`, unsupported-media-type `415` on POST operations, operation-unsupported `404`, identity-not-found `404`, provider-contract-violation `502`, and identity-upstream-failure `502`, with problem-detail schemas or documented problem-detail `type` values where DMS emits problem details;
- a `servers` array injected with the actual route-qualified runtime base ending in `/identity/v2`;
- `paths` keys relative to that base, exactly `/identities`, `/identities/{id}`, `/identities/find`, `/identities/search`, and `/identities/results/{id}`, so the `/identity/v2` base appears only in `servers`;
- the same OpenAPI 3 `oauth2_client_credentials` security scheme and root `security` requirement DMS injects into other authenticated metadata documents;
- `202` `Location` headers for async find and search;
- `200` `Location` for incomplete results, where the value points back to the current poll URL;
- an optional create `201` `Location` pointing to the created identity's get-by-id URL, omitted only when the issued UniqueId cannot form a usable get-by-id URL within the request-line limit (D-2).

Every declared identity operation response includes `Cache-Control: no-store`. OpenAPI also declares provider-configuration `500` on all operations and the distinct terminal-job `502` problem on results, alongside the existing failure types. Results `200` continues to allow only complete/incomplete search-response payloads; terminal failure uses `application/problem+json` with `type: urn:ed-fi:api:identities:job-failed`. These headers and alternatives are part of the wire baseline.

### Wire Contract Versioning

The payload schemas are part of the public identity contract even though payloads cross the C# boundary as `JsonNode`. Story 02 stamps the served document with `x-edfi-identity-contract-version`, equal to the `EdFi.Api.Identity` contract version, and produces a deterministic wire-contract baseline from the host-owned OpenAPI document. The baseline covers operation paths, request/response schemas and their referenced components, status codes, media types, headers, security requirements, and pinned examples. Normalize ordering and replace only deployment-specific `servers` values and the injected OAuth `tokenUrl` with fixed placeholders; exclude the version stamp from the baseline comparison while asserting it separately. Security scheme/flow names, scopes, requirements, schema constraints, and descriptions remain covered.

Story 04 gates both package publication and DMS release against the immutable baseline recorded for the last published contract version. An unchanged contract version requires an unchanged baseline, even when the nupkg itself is unchanged. A contract version increment requires a reviewed compatibility diff in each direction below; prior request/response examples remain regression checks but do not establish compatibility on their own. A breaking wire change needs a separately designed contract/API version, not merely a package version bump. The one exception is D-2's create response change from `200` to `201` between contract `1.0.0` and `2.0.0`: the gate accepts it only at that version step, only with both findings present, and only when each response object equals the one pinned in `eng/verification/IdentityWireCompatibility/1.0.0-to-2.0.0.json`. The version-to-baseline association is retained with release verification artifacts; no second schema copy in the package or separately published conformance package is required.

| Consumer of the change | Required compatibility |
| --- | --- |
| Existing HTTP clients | Previously valid requests remain accepted, and responses to existing operations remain within the previously promised shapes, value sets, status/problem alternatives, and header semantics. Reject narrower request acceptance, new mandatory request fields, removal of guaranteed response fields, widened response enums, or new response alternatives unless the published contract already explicitly permits them |
| Existing identity providers on a newer compatible host | Providers remain loadable/callable under the plugin version policy, previously valid result/status combinations and payloads remain conforming, and no new required implementation member, input-handling obligation, or stricter output/context obligation is imposed. Extra host-accepted request values are not automatically safe for old providers; preserve their existing input contract |
| New identity providers | Providers target a host-supported identity contract version and must produce responses compatible with that version's HTTP clients. A newer package does not imply an older host can load it or understand new statuses; the plugin loader's version admission rules continue to apply |

“Additive” describes compatibility in all applicable directions, not merely adding a field or enum member. For example, adding a response enum value can break an old client while removing one can invalidate an old provider's output. Fail the gate for these changes even after a v1 version increment. Tests cover narrower request acceptance, widened response enums/new alternatives, new required provider members, and stricter provider-output obligations, as well as host-only schema mutation at an unchanged version. Deployment server/token URL substitutions remain excluded as specified above. A semantic diff requires explicit review when automation cannot establish compatibility; passing example validation alone is never the approval criterion.

The first publication establishes the reviewed baseline when no prior identity contract has been published. After that, a missing or unreadable published baseline fails verification rather than silently treating the current document as a new initial baseline.

## Authorization

The service claim already exists in shipped claim documents:

```text
http://ed-fi.org/identity/claims/services/identity
```

The identity claim needs no CMS migration. Supporting the identity-only client lifecycle does require the CMS validation prerequisite below.
The identity authorization middleware should use the existing claim-set graph and map operations to actions:

| Operation | Required action |
| --- | --- |
| `POST /identities` | `Create` |
| all other identity operations | `Read` |

The shipped claim also declares an `Update` action.
No identity operation maps to `Update`, and the middleware never evaluates it.

Authorization runs before the capability gate, media-type gate, the reporting of body parse and duplicate-property errors, body-shape validation, and provider call.
Parsing itself is not ordered by this pipeline: `AspNetCoreFrontend.ExtractJsonBodyFrom` buffers the body, parses it, and records any duplicate-property path before Core is entered, and `ParseBodyMiddleware` only reports the result the frontend already computed.
Ordering the reporting is what prevents unsupported deployments from revealing whether a request would otherwise have failed as malformed or unsupported.
Moving parsing itself after authorization would require changing frontend extraction, which this design does not do.

<a id="dms-1732-identity-body-parsing"></a>

> **DMS-1732 update.** For Identity create, find, and search, the frontend now forwards the unread request stream to Core. Core authorizes the request, checks whether the provider supports the operation, and validates the content type before parsing the body. If the provider does not support the operation, Core returns `404` without reading the stream.

### Authorization Strategies

The shipped identity claim declares `NoFurtherAuthorizationRequired` on every action, and identity has no relational authorization context to evaluate any other strategy against.
CMS nonetheless permits per-claim-set `authorizationStrategyOverrides` on this claim, so the middleware must state what it does with one.

The v1 policy is:

- an action whose effective strategy list is exactly `NoFurtherAuthorizationRequired` is authorized;
- an empty strategy list, an unrecognized strategy name, and any recognized strategy other than `NoFurtherAuthorizationRequired` all fail closed as invalid security configuration, not as ordinary permission denial.

This follows `ResourceActionAuthorizationMiddleware`, which validates the strategy list rather than treating action membership as the whole decision, and the backend redesign's separation of permission denial from invalid security configuration.
Failing closed is what keeps a restriction configured in CMS from being silently ignored while DMS appears to honor the claim-set graph.

### Client-to-Tenant Binding

Verifying that the URL tenant exists does not establish that the authenticated client belongs to it.
JWT validation uses one configured issuer and audience for every tenant and takes no tenant argument, so a token minted for tenant A is cryptographically valid on tenant B's route.
Claim sets resolve by name, and claim-set names are not unique across tenants, so if B has an identically named claim set granting identity access then tenant existence plus service-claim evaluation authorizes the request.

For resource requests the binding is incidental rather than absent: `ResolveDataStoreMiddleware` resolves each `ClientAuthorizations.DataStoreIds` entry through a tenant-scoped `IDataStoreProvider.GetById(id, tenant)` lookup, so a cross-tenant token fails to resolve a datastore.
Identity omits that middleware by design, which removes the only check currently binding a client to the URL tenant.
Identity must therefore add the binding explicitly rather than inherit it.

The check is an application-context lookup for the authenticated client in the URL tenant, using `IApplicationContextProvider.GetApplicationByClientIdAsync(clientId, tenant)`.
That provider already sends the tenant as a per-request header and already distinguishes a client absent from the tenant from a Configuration Service outage, so it supplies both the binding and the typed outcomes the tenant-existence check needs.

The lookup is client-scoped, not datastore-scoped.
It resolves the API client record itself, and `ApplicationContext.DataStoreIds` may legitimately be empty.
Identity reads nothing from the resolved context except the fact that it resolved, so an identity-only client with no authorized datastore still passes.
The middleware must not reject an empty `DataStoreIds`; doing so would reintroduce datastore authorization through the back door and contradict the boundary below.

Outcome mapping follows the existing `ApplicationContextRequirementMiddleware`: a client not resolvable in the tenant is `401`, and an unavailable Configuration Service is `503`.
Reusing that provider also means identity inherits its request-scoped memoization and cache, so the binding check does not add a Configuration Service round trip per identity request in steady state.

The current CMS application-create path accepts an empty datastore list and creates an initial client, but `ApiClientInsertCommand.Validator` and `ApiClientUpdateCommand.Validator` reject empty lists. [Story 00a](./00a-support-empty-datastore-assignments-in-cms-api-clients.md) makes explicit empty assignments valid throughout that lifecycle before story 02 lands. Story 02 must exercise real CMS application/client create, read, update, credential reset, and deletion endpoints, obtaining tokens and calling identity with the initial and additional clients and after update/reset. Supplying a fake empty application context alone does not prove this requirement. Empty assignments never grant resource access.

The sequence is:

1. tenant syntax validation;
2. JWT authentication;
3. tenant existence validation;
4. client-to-tenant binding;
5. service-claim authorization.

That ordering is deliberate.
Unauthenticated callers still receive `401` and do not reach tenant existence.
Authenticated callers with a valid token can receive tenant `404` before service-claim `403`; that is accepted because any middleware that calls `IClaimSetProvider.GetAllClaimSets(tenant)` must not run before DMS knows the tenant exists.
A tenant-independent pre-authorization mechanism would be a new design, not part of DMS-1413.

Because a tenant `404` is observable to any authenticated client of any tenant, the tenant-existence response discloses tenant existence.
That is inherited from the existing frontend fixed-route behavior and is not changed here; the binding check above is what prevents the disclosure from becoming cross-tenant access.

Service-claim authorization depends on `IClaimSetProvider.GetAllClaimSets(tenant)`, whose CMS-backed implementation is not tenant-safe under concurrent cold cache misses.
That defect is pre-existing and is not identity's to carry, but identity adds a caller to the affected path, so its correction is a named prerequisite rather than an open follow-up.
See [Prerequisites](#prerequisites).

### Revocation and Cache Visibility

Identity does not promise immediate client or permission revocation. `CacheSettings.ApplicationContextCacheExpirationSeconds` and `CacheSettings.ClaimSetsCacheExpirationSeconds` both default to 600 seconds, independently of the 60-second identity tenant snapshot. Deleting a client in CMS can leave a previously cached successful binding usable by an already-issued token until that application entry expires or is invalidated. Removing an identity action from a claim set can leave the old permission usable until that tenant's claim-set entry expires or is invalidated. Token expiry, including configured JWT clock skew, can reject a request sooner. These are remaining cache lifetimes, not two sequential ten-minute delays, and the tenant snapshot TTL is not a revocation bound.

The effective window depends on which fact changed, when each replica last fetched it, in-flight fills, and the token's claims/lifetime. Changing the application's assigned claim-set name does not rewrite the `scope` in an already-issued token; cache invalidation alone does not replace that token-carried claim. Provider namespace-grant caches have their own documented visibility window. Do not publish a universal ten-minute revocation guarantee for all configuration changes or describe credential reset as invalidating already-issued JWTs. Requests/jobs already accepted are not cancelled by a subsequent configuration change; later requests and polls reevaluate the applicable host and provider checks.

The operator guidance uses existing mechanisms:

- For claim-set content changes, when `AppSettings:EnableClaimsetReload` is enabled, `POST /management/{tenant}/reload-claimsets` (multitenant) or `POST /management/reload-claimsets` (single-tenant) refreshes the addressed entry on that replica. `CachedClaimSetProvider.GetCacheKey` preserves tenant spelling for lookup, locking, and invalidation: `/North/...` and `/north/...` can warm separate entries, and reloading `North` does not invalidate `north`. A successful reload on every replica therefore does not establish revocation for every casing. The single-tenant route has one default key. Reload does not clear application contexts or change token claims.
- To clear every cached tenant-spelling variant, drain requests/fills and restart every serving replica, clearing the process-local claim cache before traffic resumes, or wait for all previously cached entries to expire. Reloading known spellings can refresh those entries but is not a complete purge when other variants may have been used. Verifying only the canonical spelling is insufficient. Cache-key normalization is a possible shared-provider follow-up; this epic preserves existing claim-cache keys and documents their operational limitation.
- Application-context reload is currently an internal provider method, not an operator HTTP endpoint. With the repository's default in-process cache configuration, draining requests/fills and restarting each serving replica clears its application cache; otherwise wait for expiry. A deployment adding a distributed cache must also invalidate its relevant entries and local copies; a process restart alone must not be represented as sufficient for that configuration. This epic adds no cache-administration API.
- If access must stop before those windows elapse, the operator must stop the affected traffic at its deployment access boundary while changing CMS/provider policy and refreshing or restarting affected replicas. For claim changes requiring revocation across all tenant spellings, use the full drain/restart procedure above; successful exact-spelling reloads are not a substitute. Verify denial using the original token and case-variant tenant routes on each serving replica before resuming traffic. That verification supplements the full cache reset rather than proving untested entries are gone. A restart still requires normal host startup prerequisites to succeed.

Story 02 tests warmed caches with real CMS client deletion and claim-action removal separately, using a still-valid original token: prior cached access may continue, expiry/invalidation observes the change, and denied requests/polls never invoke the identity operation. Use a controlled clock for expiry tests and verify replica-local reload behavior rather than assuming one invalidation clears every process. Claim-set reassignment is tested/documented separately from editing the contents of the token-named claim set.

The claim-revocation test warms both `North` and `north`, removes identity permission, and reloads only `North`: that spelling is denied while the previously cached `north` entry may still authorize. After expiry of the remaining entry, or a drained process restart clearing all claim entries, both spellings are denied. This demonstrates the documented limitation and recovery procedure; it does not normalize keys or weaken the provider context-equality contract.

## Tenant and Route-Qualifier Boundary

`TenantValidationMiddleware` remains responsible for tenant presence and syntax.
Add a Core identity-only `ValidateTenantExistsMiddleware`.
When multitenancy is enabled and the tenant is confirmed absent, it returns `404` without calling the claim-set provider or identity provider.
When multitenancy is disabled, it is a pass-through.

It uses a complete tenant-list snapshot, independently of the frontend validator's datastore-backed cache, because that path cannot produce the outcomes this design requires.

**Why the existing path cannot answer the question.**
`TenantValidator.ValidateTenantAsync` returns a bare `bool` and reaches it through a general exception catch, so a Configuration Service outage on a cache miss is indistinguishable from a nonexistent tenant and a cancellation is swallowed on the same path.

Its `catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)` clause is unreachable dead code, for two independent reasons: `LoadDataStores` converts every `HttpRequestException` into an `InvalidOperationException` before it can propagate (`Configuration/ConfigurationServiceDataStoreProvider.cs:126`), and `ConfigurationServiceResponseHandler` throws with the message-only constructor, leaving `HttpRequestException.StatusCode` null in any case (`Security/ConfigurationServiceResponseHandler.cs:43`).
Every outcome therefore lands in the general catch and returns `false`.
A typed result introduced only at the middleware layer would be a typed result over a single undifferentiated failure.

Its data source is wrong for the question as well.
`LoadDataStores` decrypts each data store's primary connection string, and an undecryptable primary fails the whole tenant load (`Configuration/ConfigurationServiceDataStoreProvider.cs:525`).
An unrelated datastore misconfiguration — a rotated encryption key, a corrupt stored connection string — would therefore make an existing tenant read as nonexistent and block identity requests that need no datastore at all.
That is precisely the coupling `ResolveDataStoreMiddleware`'s omission is meant to remove.

This is **request-time independence**, not host availability despite startup failure. The host must first complete its fatal datastore, schema, and mapping initialization. Story 02 starts a valid host, then makes a tenant's datastore configuration unloadable or undecryptable while leaving tenant/application/claim lookups available, forces a fresh identity tenant lookup, and proves the request succeeds without loading datastores. Startup/readiness changes or survival of a process restart with invalid datastore configuration require a separate design.

**The lookup this design uses instead.**
DMS already has a tenant-only path, and identity uses it rather than introducing one.
`IDataStoreProvider.LoadTenants()` fetches tenant names from the Configuration Service `v3/tenants/` endpoint, which CMS exempts from tenant-header resolution "for tenant management before tenants exist" (`Middleware/TenantResolutionMiddleware.cs:43`); it sends no `Tenant` header and projects nothing but names (`Configuration/ConfigurationServiceDataStoreProvider.cs:414-454`).
No data store is read and no connection string is decrypted.

That path also carries absence without depending on status plumbing.
A tenant is confirmed absent when a **successfully fetched** tenant-name list does not contain it, so the absent signal is set membership over a successful response rather than an error status.
No new Configuration Service endpoint or response-handler status change is needed to derive those outcomes. Cancellation does require DMS provider/interface changes, assigned below.

Three specifics the middleware must get right:

1. **An empty list is evidence of absence only if the fetch genuinely succeeded, and the middleware cannot establish that on its own.** `FetchTenants` collapses a null-deserialized body to `[]` and returns it as an ordinary result (`:447-450`), so by the time `LoadTenants` returns, a parse failure is indistinguishable from a genuinely empty tenant set and every tenant would read as absent. The distinction has to be preserved where it is currently discarded, in the loader, and surfaced to the caller; a middleware-only rule cannot recover it. This is a change to `ConfigurationServiceDataStoreProvider`, not only to the identity middleware, and the API-surface story owns it.
2. **Failures must arrive as an outcome, not an exception.** `LoadTenants` wraps transport and JSON failures in `InvalidOperationException` (`:383`, `:397`). The identity check maps those to `unavailable` rather than letting them escape as a `500`, and lets `OperationCanceledException` for the request's own token propagate untouched.
3. **The cache is its own complete snapshot.** `TenantExists` reads `_instancesByTenant`, which only `LoadDataStores` populates (`:348`), so it cannot serve as the fast path. The identity check holds an immutable, successfully fetched full tenant-name set, using the existing case-insensitive tenant-name convention, with a 60-second freshness interval measured from successful refresh completion. Presence in a fresh snapshot answers immediately. Absence in a fresh snapshot triggers one shared early refresh, so a newly created tenant is recognized within seconds instead of lagging for the full interval, but only once the snapshot is at least 5 seconds old, so successive unknown names cannot drive back-to-back full-list fetches; a failed early refresh answers from the still-fresh snapshot. Cached membership can lag tenant deletions for that interval; once it expires, callers wait for refresh rather than receiving stale membership.

On a cold or expired snapshot, all callers on one DMS process join one shared refresh, regardless of requested tenant name. Replace the snapshot atomically only after a complete, valid response. Never serve stale membership after expiry when refresh fails: return `unavailable`, retain a shared failure result for a 5-second retry cooldown, and then permit one new refresh. This bounds full-list fetches for successive unknown names during both healthy operation and an outage. A successful empty list is a fresh empty snapshot; null or malformed content (including null entries or missing/blank names) is a failure, not a partial snapshot from which absence can be inferred. Coordination is per process, not a new distributed-cache requirement.

The shared tenant refresh uses a 30-second maximum duration linked to host shutdown (an existing shorter HTTP timeout may end it earlier), not the first request's cancellation token. Each caller awaits it with its own request token; cancelling a caller ends that wait promptly without cancelling other callers' work or publishing an absence result. The coordinator and upstream dependencies must outlive individual request scopes; a fill must not capture request-scoped services that an aborted waiter can dispose. A fill may finish and populate the cache after all callers leave, but cannot run past its timeout or host shutdown. Refresh timeout becomes `unavailable` for live callers; request cancellation propagates for the cancelled caller. Tests use a controlled clock and blocked CMS transport to cover different unknown names concurrently, fresh misses, expiry, failure cooldown, cancellation, and recovery.

A by-name existence endpoint on CMS could reduce full-list transfer size on refresh.
That is an optimization, not a prerequisite, and is recorded as a follow-up rather than pulled into this epic.

The identity check returns three typed outcomes:

| Outcome | Meaning | DMS response |
| --- | --- | --- |
| exists | the tenant is confirmed present | continue the pipeline |
| absent | Configuration Service confirmed the tenant does not exist | tenant `404` |
| unavailable | the existence question could not be answered | `503` service-unavailable problem |

Only confirmed absence becomes a `404`.
`OperationCanceledException` for the request's own cancellation token propagates and is never converted into any of the three outcomes.
`ApplicationContextResult` is the existing precedent for this shape, and the client-to-tenant binding check already reports through it, so both checks report absence and unavailability through one outcome vocabulary even though they query different Configuration Service resources.

`ResolveDataStoreMiddleware` stays omitted.
Identity does not select a datastore and does not require `ClientAuthorizations.DataStoreIds`.
An identity-only client with no authorized datastore can call identity endpoints if its claim set authorizes the identity service claim.

Configured route qualifiers are still extracted by the fixed route pattern and passed to the provider as `IdentityRequestContext.RouteQualifiers`.
DMS does not match them against authorized datastore instances.
The provider must enforce namespace authorization as specified below; tenant binding and a valid qualifier value alone do not grant access to the selected registry.

### Namespace Authorization

v1 requires an explicit provider-owned namespace access policy, enforced for the authenticated `ClientId` on every operation, including create/get/find/search and results polling. Host tenant binding and service-claim authorization remain necessary but are not sufficient. Resolve the namespace and check the grant before reading identities, searching, issuing an id, or accepting a job; checking ownership only when a token is polled does not protect new requests in another namespace.

The provider documents its policy source (for example deployment-managed client/namespace grants or an upstream authorization service), how grants are administered, which operations they permit, cache/invalidation behavior, and the context equality rules used. No matching grant means deny; a valid but unauthorized namespace and an unknown namespace both return provider `NotFound`, mapped to identity-not-found `404`, without performing identity work or exposing namespace/person details. An unavailable policy source must not become an implicit grant: the operation throws and DMS returns sanitized upstream-failure `502` when authorization cannot be established. Cached grants remain subject to their documented lifetime; they are not an immediate-revocation guarantee.

A deployment that intentionally permits tenant-wide identity access can express an explicit grant for all clients in that tenant that have already passed the relevant host service-action check. That broad grant must be configured and documented; it cannot be inferred from the existence of the tenant/registry or the absence of client-specific rules. This permits both independent district registries with restricted access and deliberate tenant-wide access without a new DMS authorization engine, datastore dependency, public contract member, or discovery mode. Even a broad namespace grant never permits redeeming another client's async job.

The fixture policy grants client A access to district A and client B access to district B within the same tenant, with both clients authorized by the host for identity Create/Read. New get/find/search/create requests from A to the valid district B must be refused before lookup, issuance, or job creation; A's own namespace succeeds. Results require both a current namespace grant and matching job ownership, so revoking a grant also blocks polling previously owned jobs once that policy change is visible. Test policy-source failure and an explicitly configured tenant-wide grant as well as missing grants; use valid host-authorized contexts so these tests reach provider authorization.

### Cancellation Through Configuration Service Lookups

Story 02 owns cancellation support in `IDataStoreProvider.LoadTenants`, its loader/HTTP implementation, `IApplicationContextProvider`, `IConfigurationServiceApplicationProvider`, and their cached and CMS implementations, including reload methods and affected callers/test doubles. These methods currently take no token, and the application provider's general catch currently maps cancellation to `Unavailable`. Add trailing cancellation parameters (defaults may preserve existing non-identity callers), forward them through CMS token acquisition, HTTP send and response-body reads, and rethrow cancellation of the supplied operation token before general exception mapping. Identity always passes its required request token explicitly.

Application-context cache fills use the cache's coordinated fill token for upstream work and each caller's request token for its own wait; a single cancelled waiter must not cancel a fill still needed by another. Cancellation is never cached as `NotFound` or `Unavailable`, and request memoization must not capture a cancelled caller's wait as the shared result. Existing application-cache keys, expiration, success-only caching, and tenant binding remain unchanged. Cache coordination may cancel upstream work once all participants have cancelled; unlike the tenant snapshot's host-owned refresh, it need not continue warming after everyone leaves.

Apply the same caller-wait rule to identity service-claim retrieval: story 02 adds cancellation parameters through `IClaimSetProvider`, `IConfigurationServiceClaimSetProvider`, their cache and CMS implementations, including lock waits, token acquisition, and HTTP reads. Retain story 00's per-request headers. If a shared claim fill continues for other callers, the aborted identity request stops awaiting it. Check request cancellation before resolving/calling the identity provider, including after cache hits. Any fill that outlives a caller uses dependencies independent of that caller's request scope. These are internal DMS changes required by the new path, not a rewrite of existing fixed-service facades.

Tests block CMS separately at token acquisition, tenant retrieval, application lookup, and claim retrieval, cancel `HttpContext.RequestAborted`, and assert prompt cancellation with no identity provider invocation and no synthetic `401`, `404`, `503`, or `502`. Paired waiters prove the remaining caller can still finish. Live-caller transport failures retain each lookup's documented failure behavior. Because these providers are shared, story 02 also covers existing resource/fixed-route callers with identity disabled, preserving tenant-specific cache keys, header isolation, failure classification, and normal successful behavior. Story refinement may separate those implementation changes into prerequisite PRs without changing this design's ownership or delivery dependencies.

## Pipeline

Identity is a fixed-service pipeline.
It does not use ApiSchema resolution, resource mapping, backend mapping, profile resolution, fingerprint validation, or datastore resolution.

JSON-body operations (`POST identities`, `POST identities/find`, `POST identities/search`) use:

1. `RequestResponseLoggingMiddleware`
2. `CoreExceptionLoggingMiddleware`
3. `TenantValidationMiddleware`
4. `JwtAuthenticationMiddleware`
5. `ValidateTenantExistsMiddleware`
6. `ValidateClientTenantBindingMiddleware`
7. `ServiceClaimAuthorizationMiddleware`
8. `IdentityOperationCapabilityMiddleware`
9. `ValidateContentTypeMiddleware`, parameterized to baseline JSON only
10. `ParseBodyMiddleware`
11. `DuplicatePropertiesMiddleware`
12. `IdentityHandler`

Body-less operations (`GET identities/{id}`, `GET identities/results/{id}`) use steps 1 through 8 and then `IdentityHandler`.
They do not perform content-type or body parsing.

`IdentityOperationCapabilityMiddleware` maps the route to the provider capability required for that operation and returns operation-unsupported `404` before any POST body validation when the capability is absent.
This preserves the "enabled with no plugin" behavior: all five operations return not-implemented semantics even for malformed POST bodies.

`IdentityHandler` is responsible for:

- rejecting blank route values that are present but empty;
- validating request body shape;
- building `IdentityRequestContext`;
- calling the provider inside the provider-only exception boundary;
- mapping result status to HTTP;
- enforcing required-value invariants and request-token usability.

### Provider Execution and Exception Boundary

The sanitized provider boundary covers three call sites: request-scoped activation (including constructors, dependency activation, and registration factories), the `Capabilities` getter, and each identity operation invocation. The capability middleware uses this boundary for activation/getter access before the handler; an exception wrapper only inside `IdentityHandler` is insufficient. Keep each protected call narrow so unrelated host validation, authorization, or response-mapping failures are not relabeled as provider failures.

- Activation or capability-getter failure while the request is live returns `500` with `type: urn:ed-fi:api:identities:provider-configuration`, title `Identity provider configuration failure`, and detail `The identity provider could not be initialized or its capabilities evaluated.` Do not include exception messages, dependency names, or constructor arguments in the response. No operation is invoked after either failure.
- An exception from an operation invocation while the request is live remains `502` with `type: urn:ed-fi:api:identities:upstream-failure`. It establishes no terminal job state.
- Check request cancellation before activation, getter access, and invocation. `OperationCanceledException` after request cancellation propagates with no replacement problem response; provider-controlled exception messages must not leak through outer cancellation logging either. If outer logging would serialize the original exception, propagate a sanitized `OperationCanceledException` carrying the request token without the provider message or inner exception, retaining the original only at `Debug`. A live-request cancellation exception follows the relevant failure classification above.

For all three call sites, host failure-level logs contain only exception type, stage, operation, trace id, and stack frames; the message and full exception object are restricted to `Debug`. Do not store the raw exception in `RequestInfo.CaughtException` or rethrow it into a logger that emits the complete exception at the failure level; do not use `Exception.ToString()` as a stack trace because it includes messages and inner exceptions. This specifies host handling of request-time provider execution, not an enforcement mechanism for logs a fully trusted plugin writes itself or a change to plugin-loader startup policy.

Tests exercise a throwing registration factory/constructor, throwing capability getter, and throwing operation, including nested exceptions containing sentinel person data. Assert classifications, no invocation after activation/getter failure, and absence of those messages in the client response and every non-Debug host log. Verify the getter is read once and both capability checks use its captured value. Test cancellation at these boundaries as well.

The four inbound protocol checks are:

1. media type;
2. well-formed JSON;
3. no duplicate property name anywhere in the body;
4. expected JSON shape: object for create, array of strings for find, and array of objects for search.

The two outbound protocol checks are:

1. required values are present for the status returned;
2. an async request token can be carried in one URL path segment.

### Request Logging and Identifier Exposure

Reusing the existing request logging is correct for trace correlation and wrong as-is for these two routes, because identity is the only DMS surface whose route values are natural-person identifiers and result-set handles rather than opaque resource ids.

Both layers place the resolved request path into a structured `Path` property and into the rendered completion and failure messages: the frontend at `Infrastructure/LoggingMiddleware.cs:27` and again in the `HttpRequestCompleted` / `HttpRequestFailed` message templates, and Core at `Middleware/RequestResponseLoggingMiddleware.cs:31`.
`GET /identity/v2/identities/605943412` would therefore write a person's UniqueId at `Information` on every successful lookup, and a results poll would write the request token, a sensitive handle whose use also requires the issuing client's authenticated context.
`LoggingSanitizer` does not prevent this. It exists to stop log injection — it neutralizes control and layout characters — and a UniqueId survives it unchanged, as it must.
This conflicts with the repository logging policy's "do not log sensitive data" principle (`docs/LOGGING.md:9`).

For identity routes only, both layers log the **route template** in place of the resolved path: `/identity/v2/identities/{id}` and `/identity/v2/identities/results/{token}`, with the tenant and route-qualifier segments retained as literals because they are deployment topology rather than person data.

The substitution is scoped to identity routes rather than applied globally.
`Path` is a documented collector-contract property defined as "sanitized request path without the query string" (`docs/LOGGING.md:71`), and redacting resource ids across all of DMS would change that contract for every existing consumer.
Substituting a template keeps `Path` present, a path, and sanitized, so collector rules that filter or group on it continue to work.

Redacting the two DMS middlewares is necessary and, on its own, ineffective.
ASP.NET Core's own `Microsoft.AspNetCore.Hosting.Diagnostics` emits request-start and request-finish events carrying the full URL, and the shipped `appsettings.json` sets `Serilog:MinimumLevel:Default` to `Information` with no `Override` for `Microsoft.*`, so those events are emitted by default and would carry the UniqueId or results token regardless of what the DMS middlewares log.
The feature must therefore cover framework logging as well, and the mechanism must not blind non-identity routes: a blanket `MinimumLevel` override for that category would remove request diagnostics for every route in DMS, which is a worse trade than the one it fixes.
The story selects the narrowest mechanism that suppresses or rewrites those events for identity routes only.

Tests must assert the absence of the identifier in **both** the structured `Path` property and the rendered message, at both DMS layers **and** in the framework's own request events, for a success and a failure response.
Asserting only the structured property leaves the rendered message — which is where the value is interpolated for the console sink's `RenderedMessage` — unchecked.

The instruction elsewhere in this design to log provider exceptions rather than return them carries the same obligation in the other direction.
A provider's exception message is upstream text that DMS does not control and may quote a submitted name, birth date, or identifier.
Identity's host exception logging follows the provider boundary above for activation, capability evaluation, and invocation: exception type, stage, operation, trace id, and stack frames at the failure level, with messages/full exceptions only at `Debug`.
This prevents those host error paths from exposing upstream exception messages at the default production level while leaving an operator-enabled diagnostic channel; it cannot constrain a plugin's own logging.

## Provider Lifetime and Resolution

The plugin architecture permits a contributed registration to use any lifetime, including scoped, so the identity contract must state how the host resolves the provider rather than leaving it to the implementer.

`IApiService` is registered as a singleton and caches its pipelines, so `ApiService` must not take `IIdentityService` as a constructor dependency.
Constructor-injecting a scoped registration into a singleton either fails scope validation or captures one request's instance for the process lifetime, and capturing a transient has the same effect.
Because ASP.NET Core enables scope validation only in the Development environment by default, a captured-scoped provider would not fail startup in a released deployment; it would silently share one tenant's instance across every request.
A startup guard is therefore not a substitute for specifying the boundary.

The rules are:

- the provider is resolved from the Core per-request scope through `RequestInfo.ScopedServiceProvider`, following `UpsertHandler`, `ApplicationContextRequirementMiddleware`, and `ResolveDataStoreMiddleware`;
- it is resolved once per request and the same instance serves the capability check and the invocation, so a provider cannot observe a capability set that differs from the one its call was gated on;
- all three lifetimes are supported, and an implementer may choose whichever its integration needs;
- DMS never disposes the instance itself; a scoped or transient registration is disposed with the request scope and a singleton lives for the process;
- a provider must be safe for concurrent calls across requests, because a singleton or transient registration gives DMS no per-request isolation. A scoped registration is called at most once per request but its captured dependencies may still be shared.

Tests must include a provider whose registration is scoped and whose own dependency is scoped.
A singleton test fixture cannot detect a captured-scope defect.

## Async Token Rule

Find and search may return asynchronous `Success` with a request token instead of a payload.
Results polling uses `GET /identity/v2/identities/results/{token}`.

A usable request token is:

- not null;
- not blank or whitespace;
- contains no `/`;
- contains no `\`;
- contains no control character;
- is not exactly `.`;
- is not exactly `..`;
- compares ordinally equal to `Uri.UnescapeDataString(Uri.EscapeDataString(token))`;
- **escapes to at most 1024 characters** under `Uri.EscapeDataString`;
- **composes a poll path that fits the deployment's request-line budget**, evaluated on the fully qualified path DMS is about to emit.

An unusable token is provider contract misuse.
DMS returns `502` with no `Location` header.

DMS composes the `202 Location` by applying `Uri.EscapeDataString(token)` and appending the escaped value as the final route segment.
On the return leg, DMS passes the framework-decoded route value to `ResultsAsync` character-for-character and performs no second unescape.
This pins tokens such as `50%25`, which should arrive at the provider as `50%25`, not `50%`.

The exact dot segments `.` and `..` are excluded even though they escape to themselves and round-trip through `Uri`.
As path segments, they are relative-path navigation tokens rather than opaque data, so the poll URL is not guaranteed to return as issued through clients and proxies.
Longer dotted values such as `...`, `a.b`, and `.hidden` are ordinary data and remain valid if they satisfy the other rules.

### Why Length Is a Usability Rule

The character and round-trip rules above constrain what a token *contains* and say nothing about how much of it there is, so a token can satisfy every one of them and still be impossible to poll.
The failure is not hypothetical: a long ASCII token passes each check, the find or search request returns `202` with a `Location`, and the follow-up `GET` to that exact `Location` is rejected by Kestrel with `414` before any DMS middleware runs, because the composed request line exceeds `MaxRequestLineSize`.
DMS configures only `MaxRequestBodySize` (`Program.cs:92`) and leaves the request-line limit at the Kestrel default of 8,192 bytes, so the default applies.

Handing a client a `202` whose `Location` cannot be fetched is a worse outcome than refusing the token, because the async job has already been accepted by the provider and the client has no other handle for it.
Length therefore belongs in the usability rule, where an unusable token is caught before the `202` is written rather than one round trip later.

Two limits are needed because they fail differently:

- The **1024-character escaped ceiling** is the contract's fixed, provider-facing rule. It is stated on the escaped form because that is what occupies the URL, and escaping is expanding: `Uri.EscapeDataString` turns one reserved ASCII character into three characters and one non-BMP character into as many as twelve, so a raw-length rule would not bound the emitted path.
- The **composed-path check** is the deployment-facing rule, because the ceiling alone cannot be sufficient. The poll path also carries the configured path base, the tenant segment, and every route-qualifier segment, all of which vary per deployment and none of which the provider knows. DMS evaluates the actual composed path, so a token that fits a single-tenant root-path deployment and overflows a multitenant qualified one is refused on the deployment where it overflows.

1024 is chosen to sit far below the default budget with room for a realistic qualified prefix, while remaining well above any opaque job handle a provider needs — a signed handle or base64 blob is comfortably inside it.
Implementer documentation should additionally recommend keeping escaped tokens at or below 256 characters for maximum interoperability, since intermediate proxies commonly enforce total-URL limits near 2,048 bytes that DMS cannot observe.

Boundary tests must exercise the ceiling and the composed-path check together, not just the ceiling: a token at the limit and one character past it; a token that fits at the root path and overflows under a tenant plus route qualifiers; and a token whose *escaped* form crosses the limit while its raw form does not, which is the case a raw-length implementation would wrongly admit.

### Async Job Obligations

The token rules above establish only that a token survives a URL round trip.
They establish nothing about ownership, context binding, retention, or durability, and a provider could satisfy them with a process-global token-to-result dictionary.
That would let a token submitted under one tenant and qualifier set be redeemed under another, and would make a poll return `404` after a restart or when it reaches a second replica.
DMS holds no job state and cannot enforce any of this, so these are provider obligations that the contract documentation must state and the implementer guide must repeat.

A provider must:

- bind each accepted job to the `Tenant`, `RouteQualifiers`, and `ClientId` of the request that created it, and treat a poll whose context does not match as `NotFound` rather than returning the job;
- keep results retrievable for a documented retention period, and answer a poll after expiry as `NotFound`;
- answer repeated polls of an unexpired complete job with the same result, because polling is a `GET` and clients may retry it;
- represent a definitively failed accepted job with results-only `JobFailed` as specified below; `InvalidProperties` remains a diagnosis of invalid client input, and an exception fetching job state is not a terminal answer;
- make results retrievable from any replica that serves the same deployment, or document that the integration is single-replica only;
- document whether accepted jobs survive a provider restart.

Results are scoped to the issuing client, not shared across the tenant.
This is the v1 security boundary. Future sharing must be explicitly authorized rather than silently weakening existing job ownership.
A provider whose upstream system shares results within a tenant must still gate the poll on `ClientId`. Documentation cannot waive this requirement; a provider that shares jobs across clients is nonconforming. Tenant-wide sharing would require a future explicit authorization mode with configuration, discovery, and tests.

Request cancellation does not cancel an accepted job.
Once find or search has returned an async `Success` with a token, DMS has already answered `202` and the client's connection is irrelevant to the job.
Cancellation propagation applies to the provider call in flight, not to work the provider accepted on a call that already returned.

### Terminal Job Failure Versus Failed Poll

`ResultsAsync` returns `JobFailed` only after the provider establishes that the accepted job has failed permanently. DMS maps it to `502 application/problem+json` with `type: urn:ed-fi:api:identities:job-failed`, title `Identity job failed`, and detail `The accepted identity request failed permanently. Stop polling this job.` No provider payload, error message, token, or `Location` is returned. The problem `type`, rather than the HTTP status alone, is the portable terminal signal; it is distinct from both upstream-failure and provider-contract-violation `502`s.

The provider retains the terminal state for its documented job retention period and returns the same terminal classification on repeated authorized polls while that state is retrievable. Per-request trace identifiers may differ. Ownership checks apply before revealing terminal state; mismatched contexts return `NotFound`, and expired jobs return `NotFound`. If the terminal record itself cannot be read during an outage, the poll can fail with upstream-failure rather than pretending to know its state.

An exception during polling means that poll did not obtain a job answer. DMS returns the ordinary sanitized upstream-failure problem without declaring the job failed or deleting it. A temporary poll failure must leave an otherwise unexpired job retrievable when the dependency recovers. Clients may retry a failed poll under their bounded retry policy, but an upstream-failure `502` does not guarantee the failure is temporary or that a later poll will succeed. A terminal response tells the client to stop polling, not to resubmit the original request automatically.

The fixture tests separately prove a transient retrieval failure followed by successful polling of the same token, a terminal failure repeated with the stable terminal type, ownership denial for a terminal job, and expiry. `JobFailed` on create/get/find/search returns provider-contract-violation `502`; it does not expand their success payloads or add a host job store.

### Timeout, Retry, and Idempotency

The identity pipeline wraps no resilience pipeline, so DMS never retries a provider call and imposes no timeout of its own on one.
A provider owns its own upstream timeouts, and a timeout it does not handle surfaces as a thrown exception and therefore as identity-upstream-failure `502`.

The consequence for create is that a lost response is a client-visible hazard the host cannot close.
If the upstream system issues a UniqueId and the response to DMS is lost, the client sees `502` and a retry may issue a second id for the same person.
`TraceId` is per-request and is not an idempotency key, so it cannot be used to deduplicate the retry.

The contract does not add an idempotency key in v1. This is an accepted release limitation: advertising `Create` does not require a search capability, authoritative recovery endpoint, or upstream deduplication. A create-only provider is conforming when it documents its operator reconciliation procedure; the fixture recovery example is not a portable retry guarantee.
Instead, a provider must document how its integration behaves on a repeated create for the same identifying data: either that creation is idempotent on some upstream key, or that duplicate issuance is possible and how the duplicates are reconciled.
An implementer whose upstream system offers no such guarantee must say so, because a client cannot otherwise know whether retrying a failed create is safe.

The documented client recovery workflow is:

1. Treat a lost response, connection abort, or upstream `502` after create as an **unknown issuance outcome**, not proof that no id was issued. Do not automatically repeat create.
2. If the provider documents a supported reconciliation lookup (for example search by an immutable upstream person key passed as a custom property), use it in the same tenant/qualifier namespace. Follow `202 Location` if needed. Reuse an id only when that documented lookup establishes the original issuance; a scored demographic match alone is not proof.
3. If there are multiple candidates, no match without an authoritative absence guarantee, no supported lookup capability, or another lookup failure, stop issuance and use the provider's documented operator/upstream reconciliation process. A client retries only after that process confirms no issuance or the provider guarantees deduplication. No-match alone never makes retry safe while an earlier create may still finish.

Story 03 demonstrates a fixture create that records an issuance and then throws to simulate a lost upstream response. Its documented exact-key lookup recovers the original id without a second create. A second case without reliable lookup demonstrates stopping for operator reconciliation, with no retry. This is provider-specific recovery, not a portable idempotency guarantee, and adds no reserved custom field, host idempotency storage, or new v1 contract member.

## Error and Response Mapping

| Case | Provider called | DMS response |
| --- | --- | --- |
| Feature disabled | no | route `404` through fallback |
| Missing/invalid token | no | `401` |
| Invalid tenant syntax | no | `400` |
| Global rate limiter rejects a mapped identity operation | no | existing host `429` problem, `Retry-After` when supplied by the limiter, and `Cache-Control: no-store` |
| Nonexistent tenant with valid token | no | `404` before claim-set lookup |
| Tenant existence unanswerable because Configuration Service is unavailable | no | `503` service-unavailable problem, not tenant `404` |
| Valid token whose client does not belong to the URL tenant | no | `401` before claim-set lookup |
| Client-to-tenant binding unanswerable because Configuration Service is unavailable | no | `503` service-unavailable problem |
| No service claim or wrong action | no | `403` |
| Matched identity action with an empty, unknown, or non-`NoFurtherAuthorizationRequired` strategy list | no | `500` security-configuration problem, not `403` |
| Unsupported content type on POST | no | `415` |
| Malformed JSON or empty body | no | `400` |
| Duplicate property name | no | `400` data-validation problem |
| Wrong top-level body shape | no | `400` |
| Capability absent | no | `404` with `urn:ed-fi:api:identities:operation-not-supported` |
| Route value present but blank | no | `400` |
| Create `Success` | yes | `201`, body is unique-id JSON string, `Location` points to the get-by-id route when the UniqueId can form a usable get-by-id URL |
| GetById `Success` | yes | `200`, body is provider payload |
| Find/Search synchronous `Success` | yes | `200`, body is provider payload |
| Find/Search async `Success` | yes | `202`, no body, `Location` points to results route |
| `Incomplete` from any operation except results | yes | `502` with `urn:ed-fi:api:identities:provider-contract-violation` |
| Results `Success` | yes | `200`, body is provider payload |
| Results `Incomplete` | yes | `200`, body is provider payload, `Location` points to current poll URL |
| Results `JobFailed` | yes | `502` with `urn:ed-fi:api:identities:job-failed`, fixed sanitized terminal problem, no `Location` |
| `JobFailed` from any operation except results | yes | `502` with `urn:ed-fi:api:identities:provider-contract-violation` |
| Any operation `InvalidProperties` | yes | `400`, provider errors projected, payload ignored |
| Namespace grant missing/denied or namespace unknown | authorization only; no identity work | provider `NotFound` mapped to identity-not-found `404` |
| Namespace policy cannot be evaluated | authorization only; no identity work | sanitized identity-upstream-failure `502` |
| Provider `NotFound` for get-by-id subject miss, results token miss, or provider-owned context refusal | yes | `404` with `urn:ed-fi:api:identities:not-found` |
| `Success` or `Incomplete` missing required payload | yes | `502` with `urn:ed-fi:api:identities:provider-contract-violation` |
| Find/Search `Success` with both payload and token, or neither | yes | `502` with `urn:ed-fi:api:identities:provider-contract-violation` |
| Find/Search `Success` with unusable token | yes | `502` with `urn:ed-fi:api:identities:provider-contract-violation`, no `Location` |
| `RequestToken` returned while `Results` capability is absent | yes | `502` with `urn:ed-fi:api:identities:provider-contract-violation` |
| Provider activation or capability getter throws while request is live | activation/getter only; no operation | `500` with `urn:ed-fi:api:identities:provider-configuration`, sanitized host logging |
| Provider operation throws while request is live | yes | `502` with `urn:ed-fi:api:identities:upstream-failure`, sanitized host logging; no terminal job conclusion |
| Provider activation/getter/operation throws `OperationCanceledException` after request cancellation | affected stage only | propagate cancellation with sanitized diagnostics so the host abandons the aborted response |

The unsupported-operation `404`, tenant-not-found `404`, identity-not-found `404`, and feature-off `404` must be distinguishable by route presence or problem-detail `type` in tests.
Provider-contract-violation, identity-upstream-failure, and terminal-job-failure `502`s must also be distinguishable by problem-detail `type`. Provider-configuration `500` is distinct from the host's authorization security-configuration failure.

The problem-detail namespace is `urn:ed-fi:api:identities:*` rather than `urn:ed-fi:api:identity:*` because DMS used `urn:ed-fi:api:identity-conflict` for a document's natural-key identity, an unrelated concept, and `identities` matches this API's route and name. DMS-1632 replaced that natural-key conflict type with `urn:ed-fi:api:data-conflict:non-unique-identity`.
The upstream-failure problem title identifies Identity Management as the failing subsystem and omits provider exception details.
`IdentityError` values are not returned for upstream failures; provider details remain in structured logs.

### HTTP Response Caching

Every host-generated response for an enabled, mapped identity operation carries `Cache-Control: no-store`, including pending/complete polls, `202`, no-match results, and error responses such as authentication/authorization failures, tenant/identity/operation-not-supported `404`s, rate-limit `429`s, and provider failures. Install endpoint-aware frontend enforcement immediately after `UseRouting()` and before the global rate-limiting middleware and endpoint execution, registering a final response-header callback for the mapped identity endpoints. An endpoint handler/filter is too late: the global limiter can short-circuit before body extraction and Core execution. Preserve the header when downstream error handling replaces the response. HTTP tests exhaust the actual configured limiter and assert `429`, `no-store`, the existing rate-limit problem shape, and `Retry-After` when available, with no identity provider invocation. Other tests cover successful, early-rejected, and exception-mapped responses, including repeated polls.

OpenAPI declares the existing host `429` response and optional `Retry-After` header on all five operations, together with `Cache-Control: no-store`; include these in the wire baseline. This changes neither rate-limit configuration/partitioning nor the host's existing rejection response shape.

The policy covers the five operation endpoints, not identity metadata/Discovery, unrelated routes, disabled-feature fallback responses, or requests rejected by the HTTP server before reaching the application. It follows the response directive in [RFC 9111 section 5.2.2.5](https://www.rfc-editor.org/rfc/rfc9111.html#section-5.2.2.5). It prevents compliant private and shared HTTP caches from storing/reusing these responses; it does not delete copies retained by client applications or guarantee that already delivered results disappear when provider retention expires. Provider retention continues to describe server-side job retrievability.

### Cross-Origin Access to `Location`

The async `202` carries no body, so `Location` is the only channel by which a client learns the poll URL, and the `Incomplete` results response depends on it the same way.
That makes `Location` load-bearing in a way it is nowhere else in DMS, where it accompanies a resource the client can also address by other means.

The configured CORS policy allows the Swagger UI origin with `AllowAnyHeader()` and `AllowAnyMethod()` and is applied to the whole app (`Program.cs:107`, `Program.cs:205`), but it declares no exposed response headers.
`AllowAnyHeader` governs *request* headers on the preflight; it has no effect on which response headers script may read.
Under the Fetch standard a cross-origin response exposes only the CORS-safelisted response headers unless `Access-Control-Expose-Headers` names others, and `Location` is not safelisted.
Browser JavaScript calling identity from an allowed origin therefore receives the `202`, and reads `null` for `Location`.
The async flow is unusable from a browser, while every server-side client works, so the defect is invisible to ordinary HTTP integration tests — those read the header off the raw response and never apply the CORS layer at all.

The API surface story adds `Location` to the policy's exposed response headers.
The corresponding check asserts that a cross-origin request carrying an `Origin` header of the configured origin produces a response whose `Access-Control-Expose-Headers` includes `Location`, and does so on the `202` and on the `Incomplete` results `200`.
An assertion at that level is sufficient and is what belongs in this suite; it pins the exact header the browser rule turns on without standing up a browser harness for one header.

### Validation Error Projection

`IdentityError` carries a required `Message` and an optional `Path`, and the mapping table above says only that provider errors are "projected" into the `400`.
That leaves the client-visible half of the contract undefined: whether `Path` is JSONPath or JSON Pointer, how a provider addresses an item in a find or search array, what happens to an error with no path, what happens to two errors at one path, and which problem-detail shape results.
Search makes this concrete rather than academic — a provider validating a batch needs one agreed way to say "the third request's `FirstName` is malformed", and a client needs to be able to find it.

Identity does not invent a convention. It reuses the one DMS already emits and that the custom-validation design pins for exactly this fan-in (`custom-validation-DMS-1345/design.md:459`), extended for identity's top-level arrays.

`Path` is **JSONPath**, rooted at `$`, matching what `DocumentValidator` already produces for schema violations — keys are built as `"$." + propertyName` (`Validation/DocumentValidator.cs:308,315`) and asserted in that form throughout the existing suites. It is not JSON Pointer; `/firstName` is not a valid `Path`.

The projection is:

| Provider error | Lands in | Key or position |
| --- | --- | --- |
| `Path` set, single-object body (create) | `validationErrors` | the path verbatim, e.g. `$.firstName` |
| `Path` set, array body (find, search) | `validationErrors` | zero-based item index in JSONPath bracket form, e.g. `$[2].firstName` for the third request |
| `Path` null, empty, or whitespace | `errors` | appended in provider order |
| Two or more errors at one path | `validationErrors` | one key, messages appended to that key's array in provider order |

`validationErrors` is a `Dictionary<string, string[]>` and `errors` a `string[]` on the existing base problem object (`Response/FailureResponse.cs:52-73`), so both collections always serialize, empty when unused.

The resulting problem detail follows the same selection rule and the same literal `detail` strings `ValidateDocumentMiddleware` uses, so an identity `400` is indistinguishable in shape from a core validation `400` (`Middleware/ValidateDocumentMiddleware.cs:38-54`):

- any error landed in `errors` selects `FailureResponse.ForBadRequest` with `"The request could not be processed. See 'errors' for details."`;
- otherwise `FailureResponse.ForDataValidation` with `"Data validation failed. See 'validationErrors' for details."`.

DMS does not parse, validate, or rewrite `Path`.
A provider that emits a syntactically invalid path gets that string back as a `validationErrors` key; the alternative — rejecting the provider's `InvalidProperties` as a contract violation over key syntax — would convert a client's `400` into a `502` and lose the provider's diagnosis.
The index prefix for array bodies is the provider's to supply, since only the provider knows which request in the batch failed; DMS does not renumber or inject it.

Representative `400` bodies for each row — a create field error, a search item error, a pathless error, and two messages at one path — are pinned as response examples in the served OpenAPI document and asserted by the fixture-plugin story, so the shape is fixed before publication rather than settled by whichever implementation lands first.
That document is an artifact the epic already produces and already asserts, so pinning the shapes costs no new published artifact.

## Plugin Architecture

The identity backend is a DMS-1462 replace-cardinality plugin contract.
DMS registers a host default `NoIdentityService` implementing `IIdentityService` with `Capabilities = None`.
That host default satisfies the identity registration requirement with the feature enabled and no plugin loaded; normal host startup prerequisites still apply.

The plugin-registry story declares `IIdentityService` in `DmsPluginContracts.Registry`.
The registry entry is replace-cardinality:

- host default plus no plugin is valid;
- host default plus one plugin replacement is valid;
- two plugin replacements are fatal and the startup error names both plugins.

Plugins must register the identity service with `Add`, not `TryAdd`.
The DMS-1462 recording wrapper cannot observe a candidate descriptor that `TryAdd` declined.
This is documented as an implementer obligation.

No story before the registry/loading prerequisites may claim deploy-time plugin replacement.
The DMS-owned API story can use the host default and test doubles.

## Prerequisites

Two prerequisites must land before the identity API surface story: the pre-existing claim-set header race and consistent CMS support for clients with empty datastore assignments.

**The CMS-backed claim-set provider is not tenant-safe under concurrent cold cache misses.**
`ConfigurationServiceClaimSetProvider` mutates the shared `HttpClient`'s `Tenant` and `Authorization` default request headers per call, while `CachedClaimSetProvider`'s stampede lock is keyed per tenant, so two cold misses for different tenants are mutually unsynchronized.
One tenant's authorization metadata can therefore be fetched and cached under another tenant's key.
The window is not the startup path: `CacheClaimSetsTask` warms each tenant sequentially at boot, so concurrent cold misses occur after cache expiry or an explicit invalidation, which recurs for the life of the process.

The correction is to send the tenant on the individual `HttpRequestMessage` rather than mutating shared default headers, and to add a controlled concurrent-miss test over two tenants.
This is a one-file change onto an established pattern: `ConfigurationServiceApplicationProvider`, `ConfigurationServiceDataStoreProvider`, and `ConfigurationServiceProfileProvider` already use per-request headers, the last of them with an explicit comment saying why, and the backend redesign already states the rule for application-context retrieval.
The claim-set provider is the remaining outlier.

It is filed as its own story rather than folded into the identity API surface story, because it is a security defect on the existing resource authorization path and belongs where it can be reviewed and released as one.
The identity API surface story declares it as a dependency.

**CMS API-client create/update reject empty datastore assignments.** Application creation already permits the initial identity-only client, but the direct client endpoints prevent additional clients and updates retaining empty assignments. [Story 00a](./00a-support-empty-datastore-assignments-in-cms-api-clients.md) corrects that validation and proves the lifecycle through real CMS endpoints, preserving tenant checks and resource authorization. It needs no new identity backend or datastore schema migration. Story 02 owns the subsequent CMS-to-token-to-identity proof and the internal DMS lookup cancellation work.

## Story Breakdown

| # | Story | Depends on | Scope |
| --- | --- | --- | --- |
| 01 | Add the Identity Contract Package and Host Default | this design | `EdFi.Api.Identity`, public contract types, XML docs, `NoIdentityService`, solution entry, lock file, Dockerfile copy-list entries |
| 00 | Send the Tenant Header Per Request in the CMS Claim-Set Provider | this design | per-request `Tenant` and `Authorization` headers in `ConfigurationServiceClaimSetProvider`, concurrent two-tenant cold-miss test. See [Prerequisites](#prerequisites) |
| 00a | Support Empty Datastore Assignments in CMS API Clients | this design | CMS client create/update validation, endpoint lifecycle and resource-access regression coverage |
| 02 | Add the Identity API Surface, Pipeline, Toggle, OpenAPI, and Discovery | 01, 00, 00a | Core identity pipeline, service-claim auth, fresh shared tenant snapshot over `LoadTenants`, cancellation through DMS tenant/application/claim providers and caches, client-to-tenant binding and real CMS lifecycle proof, authorization-strategy policy, request-scope provider resolution, request/response mapping and validation-error projection, identity-route log redaction, frontend endpoints, CORS `Location`, toggle/config entries, fixed OpenAPI and wire baseline/version stamp, metadata and Discovery. Request-time datastore independence on an initialized host; CMS validation changes land in 00a |
| 03 | Register the Identity Plugin Contract and Prove a Fixture Plugin | 02, DMS-1498, DMS-1499 | `Replace` registry entry, assembly-name derivation, runtime image assembly-version assertion, replacement cardinality tests, fixture plugin, sync and async flows, custom property pass-through, enabled-without-plugin, duplicate/body/token/error cases |
| 04 | Document and Publish `EdFi.Api.Identity` | 03, DMS-1500, DMS-1501 | operator toggle docs, plugin implementer chapter, contract readme, divergence ledger, package publication lane, wire-contract compatibility gate on package publication and DMS release |

## Test Strategy

Unit tests:

- capability matrix for all five operations and unsupported-operation `404`;
- provider factory/constructor, capability-getter, and operation exceptions, including nested/cancelled exceptions: correct sanitized `500`/`502` types, no operation after activation/getter failure, and no provider message in non-Debug host logs;
- one captured capability value serves the gate and results invariant, with no extra getter read;
- context comparison covers equivalent tenant/qualifier casing, qualifier order, null tenant, missing/extra qualifiers, and case-distinct client IDs; configuration rejects colliding qualifier names;
- results-only `JobFailed` needs no payload, ignores supplied payload/errors, emits the terminal problem without `Location`, and is misuse on every other operation;
- identity-not-found `404` uses `urn:ed-fi:api:identities:not-found`, distinct from operation-unsupported, tenant-not-found, and feature-off `404`;
- find/search no-match returns `200` with an empty `Responses` array in the corresponding response group;
- operation-to-action authorization, capability checks, and ordering;
- tenant syntax, tenant existence, and claim-set ordering with a tenant-keyed or failing `IClaimSetProvider`;
- valid token plus nonexistent tenant returns tenant `404` without calling claim-set provider or identity provider;
- valid token plus existing tenant and missing identity claim returns `403`;
- no token plus nonexistent tenant returns `401`;
- two existing tenants with identically named claim sets both granting identity access: a token issued for tenant A cannot reach tenant B's identity endpoints, and the identity provider is not called;
- the client-to-tenant binding runs before service-claim authorization and its unavailable outcome returns `503` rather than `401`;
- tenant existence returns `503` and not `404` when the existence question cannot be answered, and propagates request cancellation instead of converting it to an outcome;
- the three tenant-existence outcomes are distinguishable against a Configuration Service stub, with confirmed absence classified from set membership over a successfully fetched tenant-name list rather than from an error status or exception message text;
- tenant lookup reads no datastore configuration or connection string; host availability is tested separately after successful startup;
- a fresh complete tenant snapshot answers different unknown names without refetching within 5 seconds of a successful refresh, and a later miss triggers one shared refresh; concurrent cold/expired misses share one refresh, and failure cooldown prevents repeated full-list requests;
- cancelled snapshot waiters stop promptly without cancelling live waiters, and timeout/shutdown bounds shared work; application/claim cache cancellation never poisons cached results;
- a tenants response that deserializes to null is classified `unavailable` rather than as an empty tenant set that would render every tenant absent;
- a matched identity action whose strategy list is empty, unknown, or a recognized strategy other than `NoFurtherAuthorizationRequired` fails closed as security configuration rather than `403`;
- a provider registered as scoped, with its own scoped dependency, is resolved once per request from the request scope and the capability check and invocation observe the same instance;
- enabled with no plugin returns operation-unsupported `404` before POST content-type or body validation;
- client with no authorized datastore still reaches identity provider, including through the client-to-tenant binding check with an empty `ApplicationContext.DataStoreIds`;
- route qualifiers pass through in `IdentityRequestContext`;
- content-type acceptance and rejection, including Ed-Fi profile media types rejected for identity POSTs;
- malformed, empty, duplicate-bearing, and wrong-top-level-shape bodies;
- provider exception, upstream-failure problem type, and cancellation behavior;
- token round trip, including `50%25`, reserved characters that survive the round trip, `/`, `\`, control characters, `.`, and `..`;
- ordinary dotted tokens `...`, `a.b`, and `.hidden` accepted;
- token escaped-length ceiling at the limit and one past it; a token whose escaped form crosses the ceiling while its raw form does not; a token usable at the root path and unusable under a tenant plus route qualifiers;
- validation-error projection: a path key verbatim, an indexed `$[n].property` key for an array item, a blank path routed to `errors`, two messages grouped under one key, and the problem-detail selection rule and `detail` literals matching core validation;
- identity-route logging substitutes the route template at both layers, asserted in the structured `Path` property and the rendered message, on success and failure; a non-identity route still logs its resolved path;
- provider-exception logging records type, operation, trace id, and stack trace at the failure level and the provider message only at `Debug`;
- result invariants such as missing payload, both payload and token, neither payload nor token, and token without results capability;
- `Incomplete` from any operation except results is provider contract misuse;
- a pending results poll whose payload carries wire `Status` incomplete and no result data returns `200` verbatim, not `502`;
- response-payload non-validation, proving a wrong-shaped success payload is served verbatim;
- operation-specific schema assertions reject wire `Status: "Incomplete"` for synchronous find/search but accept it for pending results; this is fixture/schema conformance, not a new host runtime check;
- request and response schemas for standard identifying attributes, unsupported-as-null semantics, ordered search-response groups, `BirthDate` as `date-time`, and `Score` as `number`/`double`;
- OpenAPI response metadata for provider `InvalidProperties` `400`, unsupported-media-type `415`, operation-unsupported `404`, identity-not-found `404`, provider-contract-violation `502`, and identity-upstream-failure `502`;
- identity contract package version and assembly version remain independent of the DMS release version.

Integration tests:

- disabled routes and disabled metadata absent;
- `Cache-Control: no-store` on all mapped identity operation responses, including actual global-rate-limiter `429` rejection before endpoint execution, early authentication/validation/capability failures, success/pending/complete polls, `404`, terminal failure, and mapped exceptions; unrelated routes and metadata are not changed;
- enabled without plugin starts and returns operation-unsupported `404`;
- real HTTP routing for `identities/results` and `identities/results/{token}`;
- async `Location` followed by polling returns the original token to provider;
- an accepted token's emitted `Location` is fetchable and reaches the results route rather than being rejected by the host before routing;
- a cross-origin request from the configured origin returns `Access-Control-Expose-Headers` including `Location`, on the async `202` and the `Incomplete` results `200`;
- served OpenAPI includes route-qualified `servers` and `oauth2_client_credentials` security metadata;
- content-type/body/duplicate/token/error cases through the real frontend pipeline;
- multitenant route context with tenant existence and route qualifiers;
- provider-contract-violation and identity-upstream-failure `502` cases have distinct problem-detail types;
- a two-tenant deployment with identically named claim sets rejects tenant A's token on tenant B's identity routes through the real pipeline;
- warmed application/claim caches expose client deletion and claim-action removal only after the applicable expiry/invalidation, tested with the original still-valid token; verify replica-local, exact-spelling claim reload with `North`/`north`, denial for both after remaining-entry expiry or full process restart, and distinguish changes to token-carried claim-set assignment;
- a Configuration Service outage during tenant existence and during client-to-tenant binding is classified as `503`, distinct from tenant `404`;
- after successful host startup, introduce an unloadable or undecryptable datastore configuration and expire the identity tenant snapshot; identity still succeeds with available tenant/application/claim metadata, without datastore reload;
- block CMS token, tenant, application, and claim retrieval in separate tests, abort the request, and prove no identity provider invocation or synthetic error response while other waiters can finish;
- real CMS endpoints provision the initial and additional identity-only clients, retain empty assignments through update and credential reset, issue usable tokens for identity, and permit client deletion; empty assignments continue to grant no resource access.

E2E tests:

- fixture plugin loaded through the plugin infrastructure once DMS-1499 exists;
- full create, get-by-id, find, search, and results flows;
- within one tenant, valid district namespaces have explicit client grants: unauthorized new get/find/search/create requests perform no identity work; missing grants fail closed, policy-source failure returns `502`, and a configured tenant-wide grant still enforces job ownership;
- synchronous find/search fixture payloads are complete; pending work yields a token;
- transient poll failure preserves the same job for successful retry; terminal job failure has its own stable problem type while retained/accessible, applies ownership checks, and becomes `NotFound` after expiry;
- case/order-equivalent contexts retrieve the same namespace/job, while different client IDs and non-equivalent contexts cannot redeem it;
- a lost-create-response fixture recovers its original issuance via its documented exact-key lookup with no second create; an unresolved outcome stops for operator reconciliation;
- independent fixture namespaces may reuse an id without returning the other namespace's person, while a shared namespace resolves that id consistently;
- custom properties pass through both directions;
- standard identifying attributes and search confidence scores appear in fixture success responses;
- two replacing plugins abort startup;
- enabled-without-plugin deployment starts cleanly and returns operation-unsupported `404`;
- Discovery and metadata list include identity only when enabled;
- a results token issued under one tenant, route-qualifier set, or client cannot be redeemed under another, proving the fixture plugin binds jobs to their issuing context;
- a fixture-plugin async job remains pollable after the DMS container restarts, or the fixture documents itself as in-memory only and the test asserts the documented `404`;
- fixture-plugin `InvalidProperties` responses in each projection shape match the pinned examples in the served OpenAPI document;
- a get-by-id and a results poll leave no UniqueId and no token in the stack's captured logs, in either the structured property or the rendered message.

No tests are run by this spike because it changes design documents only.

Package/release verification in story 04 covers compatibility in both the client and provider directions, including widened response enums/new alternatives and stricter provider obligations even when all prior examples still validate. The new `JobFailed` status and problem types are part of the initial unpublished v1 contract; this design does not treat adding them after publication as automatically compatible.

## Divergence Ledger

| # | Subject | ODS/API behavior | DMS behavior | Reason |
| --- | --- | --- | --- | --- |
| D-1 | Capability miss | `501` on all operations | `404` with identity-specific problem type | Jira requires unsupported operations to return `404` |
| D-2 | Create success | code returns `201` with `Location`; document declares `200` | `201`, unique-id string body, `Location` = the identity's get-by-id URL, omitted only when the UniqueId cannot form a usable get-by-id URL within the request-line limit | DMS-1678 follows the 7.3.2 runtime rather than its published document, so integrations built against 7.3.2 keep working |
| D-3 | GetById score | filters on `Score == 100` | no score inspection | matching/scoring is plugin-owned |
| D-4 | `502` body | may return exception object | problem+json without exception detail, with separate problem types for failed polling and known terminal job failure | avoid leaking implementation details and distinguish an unanswered poll from a terminal job |
| D-5 | Error body shape | ODS-specific error response shapes | DMS problem+json | one host failure shape |
| D-6 | Authorization granularity | claim presence only | `Create` for create, `Read` for the rest, and the matched action's strategy list must be exactly `NoFurtherAuthorizationRequired` or the request fails closed as invalid security configuration | avoid granting writes from a read-only claim, and avoid silently ignoring a strategy an operator configured in CMS on a surface that has no relational authorization context to evaluate it |
| D-7 | Feature disabled | mapped route can answer `403` | route and metadata absent | Jira requires API/OpenAPI absence |
| D-8 | Results capability | composite bit in ODS | independent `Results` bit | async polling should be explicit |
| D-9 | Async surface | separate sync/async interfaces | one interface with operation-specific result types | keeps invalid token states unrepresentable |
| D-10 | `202 Location` OpenAPI | described but not declared | declared | document the polling contract |
| D-11 | Unsupported media type | MVC binding behavior | explicit `415` | host-owned protocol concern |
| D-12 | `InvalidProperties` | `400` only on create | `400` on all operations | Jira names it as a standard delegated status |
| D-13 | Success missing value | can become empty `200` | `502` contract misuse | client cannot use an empty success |
| D-14 | OpenAPI response required lists | identity response schemas declare no `required` arrays | `IdentityResponse` declares the standard identifying attributes, `UniqueId`, and `Score` required, `IdentitySearchResponse` declares `Status` required and `SearchResponses` required only in the `Complete` shape, and each `SearchResponses` entry declares `Responses` required | providers need a documented success payload contract; the `Complete`-only scoping of `SearchResponses` keeps a pending poll legal |
| D-15 | OpenAPI nullability | identity schemas declare no `nullable` keywords, so the document forbids `null` by OpenAPI 3.0 default | standard identifying attributes are declared `nullable` in both request and response schemas, including `BirthLocation` children, and `Score` is declared `nullable` on response schemas | requests use `null` or omission for unknown values and providers represent unsupported response attributes as `null`, which the pinned document's own omission would make illegal; `Score` is nullable because an identity returned outside a search carries no confidence value, while search matches must still supply a number from 0 through 100 |
| D-16 | Operation-specific response state schemas | shared identity search-response schema | synchronous find/search `200` uses only the complete shape; results `200` permits complete or incomplete shapes with single-value `Status` enums | pending find/search work needs a polling token; a synchronous incomplete payload leaves no recovery handle |

## Risks and Open Questions

Risks:

- The full plugin path cannot be proven until DMS-1499 exists.
- `404` has several meanings: feature off, tenant not found, unsupported operation, and subject not found. Tests must distinguish by route presence or problem-detail type.
- The create response follows running ODS code (`201` with `Location`) rather than ODS's published `200`, so clients written against DMS's earlier `200` create must accept `201` (D-2).
- A published contract is permanent and additive-only.
- Feature-toggle rot is a real risk; absence tests must cover routes, metadata, listing, and Discovery.
- `IApiService` grows five methods. Interface fakes absorb that automatically, but the `ApiService` constructor gains a dependency and 13 test sites construct that class directly.
- Plugins run fully trusted in process.
- Capabilities are deployment-wide in v1.
- Parameterizing content-type validation touches existing resource write pipelines.
- Payload shape is documented but not enforced at runtime.
- Identity cannot serve through failed fatal host startup; request-time datastore independence does not change readiness or restart behavior.
- The Dockerfile explicit copy lists are easy to miss for a new project.
- Tenant existence will have two implementations until a follow-up extracts a shared helper, and the identity one returns typed outcomes while the frontend one returns a bare `bool`.
- Route qualifiers are provider context for identity, so provider documentation must explain its own qualifier refusal behavior.
- The tenant-existence check runs before service-claim authorization for authenticated callers because the claim-set provider is tenant-keyed.
- Identity omits `ResolveDataStoreMiddleware`, which is what incidentally binds a client to the URL tenant on resource routes, so the explicit binding check is the only thing preventing cross-tenant identity access.
- The binding check adds a Configuration Service dependency to every identity request, which the application-context cache mitigates but does not remove.
- Tenant existence can lag CMS changes by the 60-second snapshot freshness interval; after expiry, refresh failure returns `503` with a 5-second retry cooldown.
- The binding check must ignore `ApplicationContext.DataStoreIds`; an implementation that rejects an empty list would silently break identity-only clients, which is the one client shape this API is expected to serve.
- Async job ownership, retention, and durability are provider obligations DMS cannot enforce, so a non-conforming provider is a correctness risk the host cannot detect.
- A lost create response can cause duplicate UniqueId issuance, and v1 ships no idempotency key to prevent it.
- UniqueId case-equality differs between the two providers, so a provider issuing case-variant ids produces different person-resource outcomes on SQL Server than on PostgreSQL.
- A plugin may register the identity provider as scoped, so the provider must be resolved from the request scope rather than injected into the singleton `ApiService`; scope validation would not catch the mistake outside Development.

Open questions with recommended defaults:

- Product sign-off on ODS divergences before publishing the contract: proceed with the ledger visible.
- Per-tenant capabilities in v1: proceed deployment-wide.
- Token introspection advertising identity availability: proceed unchanged and use Discovery as the signal.
- Missing `Content-Type` on POST: accept, matching existing DMS write behavior.
- Malformed and duplicate-body problem shapes: keep existing DMS middleware shapes.
- Blank `{id}` segment: reject `400` when present but blank; let routing produce `404` when absent.
- Runtime response-payload validation: do not add it in v1.
- Tokens containing path separators: keep rejected unless a future story measures deployment behavior and changes the contract.
- Async results shared across a tenant versus scoped to the issuing client: mandatory client binding in v1; sharing needs a separately designed authorization mode.
- An idempotency key on create: not in v1; require the concrete recovery workflow and fixture proof above, including stopping for operator reconciliation when the outcome cannot be established.
- A published conformance test suite for implementers: not in this epic; the served OpenAPI document and story 04's documented obligations are the v1 answer.

## Follow-Up Items Outside Identity Scope

- `AppSettings:EnableManagementEndpoints` appears to be configured but not read by production code.
- `JwtRoleAuthenticationMiddleware` is registered but not composed into a pipeline.
- `ConfigurationServiceResponseHandler` discards the HTTP status it just read, throwing `HttpRequestException` with the message-only constructor so `StatusCode` is null for every caller. Combined with `LoadDataStores` rewrapping the exception type, this leaves `TenantValidator`'s not-found catch clause dead. Identity does not require either correction, because its tenant lookup derives absence from set membership on a successful response rather than from a status, so this stays a standalone defect rather than becoming epic scope.
- Existing fixed-service facade paths pass no request cancellation token.
- Tenant existence should eventually be unified behind one Core-side helper used by both frontend fixed routes and the identity Core middleware. The frontend validator's bare-`bool` result and general exception catch should be replaced with the typed outcomes this design specifies, so a Configuration Service outage stops reading as a tenant `404` on the existing fixed routes too.
- JWT validation is not tenant-aware at all: one issuer and audience serve every tenant, and `ValidateAndExtractClientAuthorizationsAsync` takes no tenant. Identity closes the resulting gap with an application-context binding check, but a tenant-scoped token or issuer would close it at the source for every route.
- A published conformance test package for `IIdentityService` implementers was considered and deferred. Story 04's implementer chapter documents the payload obligations and the served OpenAPI document is the artifact an implementer validates against; a shipped conformance suite would be a new public artifact with its own version, publication lane, and additive-only policy, and belongs to its own story if it is wanted. Shipping JSON Schema documents and examples inside the contract package was also considered as a middle option and set aside: the served OpenAPI document already carries the schemas and the pinned example bodies, so embedding a second copy would add a public artifact to keep in sync for no coverage the epic does not already have.

The claim-set provider's cross-tenant header race is no longer listed here.
It is now a named [prerequisite](#prerequisites) with its own story.
