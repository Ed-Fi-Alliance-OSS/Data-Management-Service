# Authorization and token issuance

[Design overview](README.md) · [Protocol](protocol.md) · [Publication](data-access.md)

A roster client needs both permission to invoke a OneRoster operation and permission for
the Ed-Fi facts used to produce its result. A school that permits reading Classes can
still deny a particular Course. A client with only a roster grant cannot read Ed-Fi resources.

## Application contract

Extend CMS application management with an Ed-Fi API access flag and an optional OneRoster
grant. For example, a roster-only vendor could have the following settings.

```json
{
  "edFiApiAccess": false,
  "oneRoster": {
    "scopes": [
      "https://purl.imsglobal.org/spec/or/v1p2/scope/roster-core.readonly"
    ],
    "sourceClaimSet": "DistrictRosterReader"
  }
}
```

On upgrade, existing applications retain Ed-Fi access and receive no roster grant. Use
the same defaults on creation. On application `PUT`, preserve each omitted setting so
an older client cannot restore Ed-Fi access or remove a roster grant. Set `edFiApiAccess`
to `false` to revoke Ed-Fi access. A `oneRoster` object replaces the roster grant and
an explicit `null` removes it.

Resolve `sourceClaimSet` by name to exactly one claim set in the tenant's applicable security
metadata. Store its ID with the grant and return its current name. A rename preserves the
assignment even if another claim set takes the old name. Block deletion while referenced.
Retain the existing claim-set setting for ordinary Ed-Fi requests.

Never copy roster scopes into the Ed-Fi claim-set list or infer grants from a claim-set
name. The [6.1 claims](../../../src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/Standards/ds61/Claims.json)
include OneRoster operation claims without the OAuth suffix. The [5.2 claims](../../../src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/Standards/ds52/Claims.json)
lack that branch. Neither proves [source access](#source-access-matrix).

Use the existing [client restrictions](../../../docs/API-CLIENT-AND-INSTANCE-CONFIGURATION.md#api-client-education-organization-scope).
Extend the CMS read used by [DMS application resolution](../../../src/dms/core/EdFi.DataManagementService.Core/Configuration/ConfigurationServiceApplicationProvider.cs)
to return one assignment with tenant context, client UUID, application ID, the client's
approval, API grants, effective organization and store IDs, namespace restrictions, ownership
tokens and assignment revision. For clients with a roster grant, include the source claim
set ID, its effective Read rules and the assigned profile definitions in the same consistent
CMS read. Advance the revision on a move or material assignment change.

CMS currently creates [default credentials](../../../src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Modules/ApplicationModule.cs#L367-L435)
before it has an application ID and updates the provider before saving a
[client move](../../../src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Modules/ApiClientModule.cs#L1020-L1108).
Enable new roster access only when the provider and the saved CMS assignment agree on the
application and revision. After a failed save, use the existing rollback or retry path
to restore that agreement. Reject OneRoster tokens for uncommitted assignments.

Use one [application cache](../../../src/dms/core/EdFi.DataManagementService.Core/Configuration/CachedApplicationContextProvider.cs)
entry per tenant and client. Reload the assignment as a unit. Once DMS observes a move,
reject OneRoster tokens from the previous application.

Protect CMS writes using the existing secured endpoint helpers. Use limited-access mappings
only for the reads DMS performs. CMS tenant selection partitions management data. Its
`Tenant` header conveys no tenant authorization. Bind roster requests to the authenticated
client and resolved tenant independently. Follow the [CMS tenancy guidance](../../../src/config/AGENTS.md#tenancy-is-not-authorization)
for hosts requiring separate management security boundaries.

## Token contract

Use client credentials at the route's existing `/oauth/token` URL. The following suffixes
complete `https://purl.imsglobal.org/spec/or/v1p2/scope/`. Match exact full scope URIs.

| Grant | Allowed GET operations in this release |
| --- | --- |
| Core · `roster-core.readonly` | The 22 collection and item operations outside Demographics |
| Full · `roster.readonly` | Same 22 today. A separate grant because nested operations differ under [§4.3][binding]. |
| Demographics · `roster-demographics.readonly` | Only getAllDemographics and getDemographics. Can accompany either roster grant. |

1. Update [TokenEndpointModule](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Modules/TokenEndpointModule.cs)
   and the OAuth request and forwarding contracts. Carry one `scope` value through form
   and JSON parsing. Support Basic client authentication. Reject duplicate parameters and
   malformed values. Preserve existing credential validation and OAuth errors.
2. At [CMS issuance](../../../src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Modules/IdentityModule.cs)
   and the provider, classify the request before applying defaults. Omitted or empty scope
   preserves Ed-Fi behavior for an Ed-Fi client. Deny it for a roster-only client. Reject
   requests mixing roster and other grants, including management scopes. Keep registration
   and management-client defaults separate.
3. For recognized roster scopes, prefer granting the requested, authorized intersection.
   For example, a Core-only application requesting Core plus Demographics would receive
   just Core. [Validate this choice on both providers](#provider-validation).
   Return `invalid_scope` for an empty intersection or an unrecognized roster scope.
   Report exactly the granted URIs in the token response as a space-separated string.
   The signed scopes must represent the same set.
   Do not silently substitute Full for Core. A global roster disablement prevents roster use.
4. Mark roster tokens with a distinct signed audience and bind issuer, client, tenant,
   application and assignment revision. In single-tenant mode use the configured single
   tenant context. Do not rely on unsigned response fields. Retain existing valid Ed-Fi
   audience behavior for Ed-Fi clients. Reject ambiguous purposes and cross-API tokens
   before store resolution, including on Change Queries and other protected service routes.

### Provider validation

Keep roster scopes out of provider defaults. Test a client granted both APIs first.
CMS [assigns the Ed-Fi claim set as a default
scope](../../../src/config/backend/EdFi.DmsConfigurationService.Backend.Keycloak/KeycloakClientRepository.cs#L95-L115).
[Keycloak](https://www.keycloak.org/docs/latest/server_admin/) applies default scope mappers
even when the client requests optional scopes. With standard configuration, verify that
omitting scope still yields an Ed-Fi token and requesting roster scopes yields only roster
authority. Check signed audience, assignment and scopes through DMS and directly at the
provider. Apply the same checks to [OpenIddict](../../../src/config/backend/EdFi.DmsConfigurationService.Backend.OpenIddict/Services/OpenIddictTokenManager.cs).

If partial grants alone would require a custom extension, prefer returning `invalid_scope`
for partially authorized requests on both providers. Agree on one behavior before implementing
it. Token isolation is required either way. Leave roster issuance disabled for any provider
that cannot enforce it and preserve ordinary Ed-Fi access.

### Introspection and revocation

At `/connect/introspect` and `/connect/revoke`, let authenticated OpenIddict clients inspect
or revoke only their own tokens. Accept either the existing audience or the OneRoster
audience, never both on one token. Keep signature, issuer, lifetime and status checks.
Both audiences share the [per-client limit](../../../docs/CONFIGURATION.md#relevant-parameters-in-appsettingsjson-configuration-service).
Revoking an active token frees one slot and makes introspection report it inactive.
Repeating the request frees no further slots. In Keycloak mode, keep delegating both
operations to Keycloak.

Keep audience validation specific to each protected API. The Management API rejects roster
tokens. [DMS validates bearer tokens locally](../../../docs/OWASP-AUTH-COVERAGE.md#dms-resource-api--stateless-bearer-validation-no-app-side-replay-cache),
so provider revocation alone does not immediately stop access.

### Changing to roster-only access

CMS saves each grant change and assignment revision together and marks affected clients
[pending synchronization](../../../docs/API-CLIENT-AND-INSTANCE-CONFIGURATION.md#application-changes)
in the same transaction. CMS stops issuing Ed-Fi tokens as soon as it saves the removal.
For either provider, clear a client's pending marker and enable its new roster grant only
when the provider confirms the current revision. After a `502 partial-sync`, the administrator
can repeat the same application update to retry pending clients.

During that delay the provider may still issue Ed-Fi tokens directly. DMS checks
`edFiApiAccess` in the effective CMS assignment before store selection. This applies to
every protected Ed-Fi route, including Change Queries and routes without a store. A cached
grant can allow access until the [application cache](#when-changes-take-effect) reloads or
expires. Once DMS sees the removal, it rejects old and newly issued Ed-Fi tokens alike.
After synchronization, the provider must also deny direct requests for Ed-Fi tokens.

If both applications allow Ed-Fi access, a move preserves [existing Ed-Fi token
behavior](../../../docs/API-CLIENT-AND-INSTANCE-CONFIGURATION.md#when-changes-reach-a-token).
An issued token can retain its previous scopes, organizations and stores until expiry.
Binding Ed-Fi tokens to the application and revision would be a separate security change.

## Read authorization

Authenticate with [DMS JWT validation](../../../src/dms/core/EdFi.DataManagementService.Core/Security/JwtValidationService.cs).
Then perform the following checks on every OneRoster request, including an item by known ID.

1. Match signed purpose, tenant, audience and client. Confirm application, revision, active
   client and grants against the effective assignment. Reload once on a revision mismatch.
   Reject a stale or moved assignment. A valid token cannot widen a newly narrowed grant.
2. Require the route operation and matching scope. Use
   [RouteContextMatcher](../../../src/dms/core/EdFi.DataManagementService.Core/Utilities/RouteContextMatcher.cs)
   to match route qualifiers against all of the client's authorized stores using the
   [OneRoster catalog](data-access.md#catalog-lifetime). Reject ambiguous matches before
   selecting the [read target](data-access.md). Empty store IDs grant no destination.
   Empty organization IDs grant no roster rows. Never replace either with broader
   application assignments.
3. Resolve source Read actions, strategies and applicable profiles for this model from
   the same assignment. If the source policy or any assigned profile cannot be resolved,
   return 503. Only an explicitly empty profile list means no profiles are assigned. A roster
   `Accept` header does not select Ed-Fi profiles. Apply field exclusions to identity inputs,
   references, filters and metadata. Apply the [record timestamp rule](resources.md#shared-record-rules).
   Reject ambiguous policy resolution, unsupported strategies and any restriction the
   compiler cannot enforce.
4. Translate the DMS restrictions into predicates over the captured fact relations. Check
   ownership, namespace, relationships and organization scope at each contributing source.
   Restrict roster rows to the client's authorized hierarchy. An ancestor can supply
   person facts only with an explicit grant for that ancestor. Evaluate
   [ancestor-owned Courses](#ancestor-owned-courses) and [district school years](#district-school-years)
   separately.
5. Apply the [resource rules](resources.md) to the remaining inputs, then the public query.
   A caller with a restricted list covering all currently loaded schools still goes through
   the same checks. A person ID alone never authorizes all that person's records.

### Ancestor-owned Courses

Use the effective Course Read policy for both direct Course reads and Class references.
Like [ODS/API][ods-course] and the [DMS port][port-course], allow schools to read a
district's Courses through the inverse organization relationship. No district assignment
is needed when the policy allows this. For inverse access, match the owner against ancestors
of the client's assigned organizations. Never descend again to a sibling school. All other
restrictions on the Course still apply.

- [6.1 defaults](../../../src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/Standards/ds61/Claims.json#L2806-L2829)
  include both `RelationshipsWithEdOrgsAndPeople` and `RelationshipsWithEdOrgsAndPeopleInverted`.
- [5.2 defaults](../../../src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/Standards/ds52/Claims.json#L2790-L2811)
  include only the first. For equivalent access, configure both strategies on Course Read
  in the roster source claim set. Leave ordinary Ed-Fi grants unchanged. Without that
  override a school-only client can lose every Class using a district Course and all
  associated Enrollments.

Permission to read a Course conveys no permission to read its owner Org, other schools,
offerings or people. Resolve those separately. Keep an authorized Course when its owner
is hidden and omit the link. This is a [known conformance gap](resources.md#known-compatibility-gaps).

### District school years

Like [ODS/API][ods-year] and the [DMS port][port-year], allow a school-only client to read
its district's [synthetic school year](resources.md#academic-sessions) when the source policy
permits reading the LEA and the school's link to it. This grants no access to the district
Org, sibling schools or people. Only authorized schools contribute calendar dates and
Session stamps. School Sessions, including Year Round, always require access to their
own school.

## Source access matrix

Required resources need Read. An absent required grant returns 403. A required record or
property that is invisible removes that result. An optional source with no Read contributes
nothing, including to fallback, ordering and timestamps. For unions, check each branch
independently and return 403 when no branch is authorized. Check descriptor Read and
namespace access before applying a [bundled translation](mappings.md#descriptor-handling).

| Result or branch | Required sources | Optional inputs with separate access |
| --- | --- | --- |
| Org | Corresponding School, LocalEducationAgency or StateEducationAgency | Parent and child sources |
| Session | Session, School and TermDescriptor | District year |
| District year | [Linked LocalEducationAgency](#district-school-years), School, CalendarDate with instructional events, CalendarEventDescriptor and Session | Additional visible schools |
| Course | Course under its effective Read policy, including any [ancestor access](#ancestor-owned-courses) | Owner Org link, CourseOffering and district year |
| Class | Section, CourseOffering, Course, School, Session and TermDescriptor | Location and period references where permitted |
| Student | Student, StudentSchoolAssociation, School | Entry grade, identification and email sources |
| Staff | Staff, StaffSchoolAssociation, School, StaffEducationOrganizationAssignmentAssociation and StaffClassificationDescriptor | Identification and email sources. StaffSectionAssociation for the teacher fallback only. |
| Contact | Contact, StudentContactAssociation and the linked student and school eligibility evidence | Publishable contact address |
| Enrollment | StudentSectionAssociation or StaffSectionAssociation plus corresponding user, Class and School dependencies | ClassroomPositionDescriptor |
| Demographics | Student branch and StudentEducationOrganizationAssociation (5.2) or StudentDemographic (6.1) | Birth fields, RaceDescriptor and SexDescriptor |

The [model-specific table](resources.md#fields-and-precedence) defines the directory and
identification inputs. A hidden assignment cannot supply a role. The [teacher fallback](resources.md#record-selection)
requires Read on StaffSectionAssociation and a visible association matching both staff and
school. A missing optional grant, hidden link or link at another school cannot supply this
evidence. Apply the same rule when resolving a staff user for an Enrollment. Include
profile and negative access cases in each operation's policy tests.

### Example source claim sets

Document and test a read-only `DistrictRosterReader` example against this matrix for each
supported standard. Leave stock claim sets unchanged. On both 5.2 and 6.1, `RosterVendor`
lacks Read on TermDescriptor, CalendarDate, CalendarEventDescriptor, StaffSchoolAssociation,
StaffClassificationDescriptor, Contact and StudentContactAssociation. It also lacks Read
on StudentEducationOrganizationAssociation in 5.2 and StudentDemographic in 6.1.
Missing TermDescriptor alone makes Classes return 403.

Include those permissions and the [5.2 Course override](#ancestor-owned-courses).
For optional fields, add Read on the relevant [directory and identification
sources](resources.md#fields-and-precedence) and descriptors such as RaceDescriptor,
SexDescriptor and ClassroomPositionDescriptor. Operators can omit optional grants to
limit the fields returned.

## When changes take effect

**Client access.** Check the OneRoster assignment or the Ed-Fi access flag on each
protected request, depending on the API. Use the existing application cache
(`ApplicationContextCacheExpirationSeconds`, default 600 seconds).
This adds a CMS dependency on cache misses for Ed-Fi routes that previously relied on the
token alone. Roster rules and profiles expire with the assignment. Ordinary Ed-Fi claim set
and profile caches keep their existing [lifetimes](../../../src/dms/core/EdFi.DataManagementService.Core/Configuration/CacheSettings.cs#L14-L19).
Roster publication cannot renew permissions. Return 403 for a known missing grant and 503
if expired access data cannot be reloaded. Measure propagation across providers and DMS instances.

**Source relationships and publication restrictions.** Capture these together with the facts
from the authorized Ed-Fi store, including consent and suppression flags where applicable.
For both placements, use [one maximum source age](data-access.md#cms-configuration) bounded
by the shortest acceptable delay for any captured restriction. A newly suppressed email can
remain visible as both email and username until readers see a replacement or the publication
expires. Each dependent projection must pass this check independently.

**Difference from Node.js.** For organization-restricted reads of Users, Enrollments and
Demographics, [ODS/API][ods-people] and the [DMS port][port-people] query relationship views
on the selected database at request time. With current views, deleting the last qualifying
link can hide a student before the roster refreshes. A stale copy can miss the deletion.
DMS initially accepts a bounded delay to keep one read path for both placements. If the
limit cannot be met, shorten the schedule and maximum age or leave the operation disabled.
Live checks would add a dependency on a current source and would need to cover publication
restrictions as well as membership.

**Withdrawal and deletion have different effects.** The standard [DMS relationship checks](../../../src/dms/backend/EdFi.DataManagementService.Backend.External/AuthObjectDefinitions.cs#L361-L453)
use the presence of a student school association, staff assignment or employment. Recording a
withdrawal or end date while keeping the relationship can leave a person visible even after
refresh. Deleting the last qualifying link removes that basis for access once the affected
projection refreshes and readers see it. Other grants and source restrictions still apply.
Keep this behavior initially. Filtering by current dates would also hide historical affiliations.

[binding]: https://www.imsglobal.org/sites/default/files/spec/oneroster/v1p2/rostering-restbinding/OneRosterv1p2RosteringService_RESTBindv1p0.html#Main4p3
[ods-course]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/AuthorizationQueryService.js#L291-L323
[port-course]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/src/services/database/AuthorizationQueryService.js#L326-L353
[ods-year]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/AuthorizationQueryService.js#L406-L445
[port-year]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/src/services/database/AuthorizationQueryService.js#L436-L470
[ods-people]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/83c898001fd556214364af5168f06b7283291db6/src/services/database/AuthorizationQueryService.js#L221-L400
[port-people]: https://github.com/Ed-Fi-Alliance-OSS/edfi-oneroster/blob/9339c9de29f5c86945b77703d89615d943e6ac55/src/services/database/AuthorizationQueryService.js#L256-L430
