# ods-7.3.2-identity-openapi.json provenance

Source URL: `https://api.ed-fi.org/v7.3/api/metadata/identity/v2/swagger.json`.
Fetch date: 2026-09-22.
Byte size: 13,507 bytes, fetched with `curl` and checked in unmodified.
OpenAPI version: `3.0.1` (declared in the document's own `openapi` field).

This is the identity metadata document served by the reference Ed-Fi ODS / API deployment at
`api.ed-fi.org/v7.3`, which runs Ed-Fi-ODS tag `v7.3.2`.
Its `paths` keys, its six component names
(`IdentityCreateRequest`, `IdentityResponse`, `IdentitySearchRequest`, `IdentitySearchResponse`,
`IdentitySearchResponses`, `Location`), and every property `type` and `format` in those six components
are identical to `Application/EdFi.Ods.Features/Resources/IdentityManagement.json` at
`https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/v7.3.2/Application/EdFi.Ods.Features/Resources/IdentityManagement.json`,
which is a Swagger 2.0 document.
The pinned fixture is the Swagger 2.0 source after the ODS runtime's own conversion to OpenAPI 3.0.1,
which is why it carries `openapi: 3.0.1` rather than `swagger: 2.0`.

`IdentityOpenApiOdsCompatibilityTests` compares this fixture with the served DMS identity document node
by node, in both directions, and asserts every difference is named in its encoded ledger.

The fixture documents a successful create as `200`, but the `v7.3.2` controller returns `201 Created`
with a `Location` header (`return Created(route, result.Data)` in
`https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS/blob/v7.3.2/Application/EdFi.Ods.Features/Controllers/IdentitiesControllerBase.cs`).
The fixture stays unmodified as the record of what ODS published; DMS follows the runtime behavior, and
the ledger's D-2 entry explains the difference.
