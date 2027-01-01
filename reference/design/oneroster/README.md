# OneRoster 1.2 Rostering in DMS

**Draft for design review · 30 December 2026**

[Architecture decision and supporting evidence](../../README.md#oneroster) · [Implementation plan](backlog.md)

An instructional application uses its Ed-Fi client credentials to request a OneRoster token,
discovers the configured service, then imports the records it can see. A district can schedule
that import between refreshes. An operator can move roster reads to a separate database without
changing where DMS sends Ed-Fi requests.

The first implementation milestone is a working **Classes collection and item**. It exercises
token issuance, a scheduled publication and the visibility of the referenced Course, School
and Session. Users and Demographics come next because a person can belong to multiple schools
and a single field can have different sources across Data Standards.

## Review guide

| Question | Design |
| --- | --- |
| What can a vendor request and how does DMS respond? | [Protocol, Discovery and OpenAPI](protocol.md) |
| How do we avoid separate business rules per database engine? | [Mapping format and compilation](mappings.md) |
| What does each object represent and how are its fields derived? | [Seven resource mappings and identifiers](resources.md) |
| Which applications, schools and source fields may contribute? | [Authorization and token issuance](security.md) |
| What is stored, where does a request read it and what changes on refresh? | [Read targets, publication and synchronization](data-access.md) |
| How do we deploy, recover and verify compatibility? | [Operations and validation](operations.md) |
| What do we deliver first and how much work is involved? | [Candidate stories, dependencies and estimates](backlog.md) |

The documents describe proposed changes. Existing capabilities are identified by links to the
repository. New contract names, settings, estimates and defaults are review proposals.

## Scope and release assumptions

- Offer 12 collection GETs and 12 corresponding item GETs. The [provider conformance
  guide, table 4.1][cert] lists 22 required rostering operations. Add the two Demographics
  operations for Ed-Fi compatibility. Aim for Rostering Core certification readiness.
- Target PostgreSQL and SQL Server with Data Standards 5.2, 6.1 and 6.2. Validate 6.2 once
  its model is available in DMS. Exercise core and extended schemas. A successful model
  bind alone does not establish support.
- Plan against Ed-Fi API v8.2. Product still needs to confirm certification submission,
  delivery expectations and any school-year deadlines for Tennessee, Delaware and Wisconsin.
  Record those decisions before making a release commitment.
- The DMS team authors, reviews, versions and ships mappings. Operators manage access,
  enablement, read targets and refresh settings. There is no customer mapping loader.
- Exclude assessment registration, mutations, other OneRoster services, additional nested
  routes, a general API framework and guaranteed incremental synchronization.

## Components and ownership

```mermaid
flowchart LR
    App[Instructional application] -->|client credentials| Token[DMS OAuth endpoint]
    Token --> IdP[CMS and identity provider]
    App -->|bearer token| API[DMS OneRoster module]
    API -->|assignment and publication| Catalog[CMS catalog]
    API -->|authorized read| Target[(Published OneRoster facts)]
    Jobs[CMS scheduled job] -->|prepare| Builder[DMS projection builder]
    Builder -->|read| Source[(Ed-Fi store)]
    Builder -->|stage facts| Target
    Jobs -->|activate validated publication| Catalog
    Models[Bundled mappings and installed model] --> Builder
    Models --> API
```

| Boundary | Existing integration point | Proposed change |
| --- | --- | --- |
| DMS frontend | [Endpoint modules](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Modules) | Register optional fixed routes, adapt queries and failures, localize OpenAPI and project the public operation list. |
| DMS core | [Request orchestration](../../../src/dms/core/EdFi.DataManagementService.Core/ApiService.cs) | Give roster reads their own pipeline. Share authentication, application resolution, store matching and policy primitives. Keep Ed-Fi resource query parsing separate. |
| DMS backend | [Plan compiler](../../../src/dms/backend/EdFi.DataManagementService.Backend.Plans) and [model contracts](../../../src/dms/backend/EdFi.DataManagementService.Backend.External/MappingSetContracts.cs) | Bind reviewed source paths, compile extraction and caller-specific reads, generate projection storage for both engines. |
| CMS | [Applications](../../../src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Modules/ApplicationModule.cs), store catalog and [background jobs](../../../docs/CONFIGURATION-SERVICE-BACKGROUND-JOBS.md) | Own grants, route settings, target assignments, schedules and the active publication reference. Extend both identity providers. |
| Deployment | [DMS provisioning](../../../docs/RELATIONAL-BACKEND.md) and CMS migrations | Provision optional projection storage and separate reader and builder access. Existing Ed-Fi stores remain usable with the feature disabled. |

## Two paths through the system

**Scheduled publication.** A CMS job asks DMS to prepare one enabled collection's source
facts for a store. DMS uses the installed schema to extract the approved columns, relationship
evidence and descriptor inputs. It retains the organization and source of every candidate.
CMS activates the validated result. Only identifiers and operational metadata cross the job
boundary. The request handler has read-only access.

**Application read.** DMS authenticates the token, checks the operation, resolves the effective
client assignment and authorizes the logical store. It chooses the assigned read target and
one publication for this request. It applies source permissions to the stored candidates,
derives visible records, then filters, sorts, counts and pages. The response includes only
authorized references and selected fields.

For example, a school can use a [district-owned Course](security.md#ancestor-owned-courses)
for the required Class reference and title fallback even if the district Org is hidden.
If the Course itself is hidden, the Class contributes nothing to the caller's total,
even on a request for titles alone.

## Why retain source facts?

In [source access tests](../../README.md#oneroster), combining two districts' staff data
before authorization let one district change the other's first page and count.
A stale copy also retained a deleted relationship. Keeping separate source
facts gives DMS the inputs to enforce today's application grants against the last refresh.
It costs storage and some query work. A prebuilt user JSON document shared by all clients
would lose the evidence required to enforce those grants.

The investigation ran experimental queries and Ed-Fi requests. It did not exercise a production
OneRoster endpoint, real token issuance or scheduled publication.

## Decisions for review

| Decision proposed here | Trade-off and point to revisit |
| --- | --- |
| Schedule DMS-managed projections through CMS, locally or on a reporting database. | Both placements use one read path. Defer operator-managed snapshots until a deployment needs them. |
| Allow up to ten minutes for readers to observe a new publication. | Include this delay in the [import window](data-access.md#consumer-synchronization-window). Expired metadata requires a successful reload before reads resume. |
| Allow [ancestor-owned Courses](security.md#ancestor-owned-courses) through the Course Read policy. | Preserves school rosters without a district-wide grant. The 5.2 roster source claim set needs an override for parity with 6.1. Omitting a hidden owner link is a [conformance gap](resources.md#known-compatibility-gaps). |
| Refresh membership and publication restrictions with source data. Reauthorize application access on each request. | [Revocation can lag Node.js](security.md#when-changes-take-effect) when its relationship views are current. Enable only where the maximum source age meets the access requirement. |
| Preserve conventional ODS/API identities and school-specific student and staff records. | Use one deterministic result on both engines. Check a small ODS/API sample only. |
| Block publication of the affected projection when distinct objects share a [public ID](resources.md#identity-and-references). | This avoids publishing ambiguous links or making records and their dependents appear deleted. If the last verified generation expires, every client of the store gets 503 for that projection, even outside the affected school. Other projections can continue. |
| Retain Node.js primary-school selection, contact roles, Class term types and source dates initially. | Report the [known compatibility gaps](resources.md#known-compatibility-gaps) during certification review. Revisit [mapping corrections](backlog.md#deferred-stories) with consumers before changing existing imports. |
| Restrict person facts to eligible sources, prefer the school then eligible ancestors and suppress ambiguous optional values. | Results can be sparser than Node.js. Review the examples with data owners before enabling each resource. |
| Bundle sources, identities, [descriptor translations](mappings.md#descriptor-handling) and simple mappings in JSON. Use C# query builders for specialized rules. | New rules require a DMS release. Defer store overrides, public extensions and MetaEd generation until needed. |

## Outstanding reviews

| When | Reviewers | Evidence to record |
| --- | --- | --- |
| Before filing stories | Product and engineering | Confirm the operation and model matrix, certification expectations, school-year deadlines and revised estimates for the OneRoster release. |
| Before enabling either provider | CMS and security | Demonstrate token isolation and effective client limits with real credentials. Agree on [partial scope handling](security.md#provider-validation) for both providers. |
| Before publishing each resource | Data owners and implementers | Check source grants, identity continuity, dates, conflicting demographic values, role fallbacks and publication restrictions against representative examples. |
| Before rollout | Operators and consumers | Agree on expected refresh time, maximum data age and acceptable access propagation delay using measured results. Validate complete imports and failure recovery. |

[cert]: https://standards.1edtech.org/oneroster/specifications/standards/v1p2/cert
