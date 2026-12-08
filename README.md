# Ed-Fi API

[![OpenSSF Scorecard](https://api.securityscorecards.dev/projects/github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/badge)](https://securityscorecards.dev/viewer/?uri=github.com/Ed-Fi-Alliance-OSS/Data-Management-Service)

This repository contains the **Ed-Fi API**, version 8 — the next major version of
the Ed-Fi API platform, continuing the lineage from the Ed-Fi ODS/API. It comprises
two applications:

1. The Ed-Fi API (the Data Management Service, or "DMS", as the internal codebase
   name), a functional implementation of the Ed-Fi Resources API, Ed-Fi Descriptors
   API, and Ed-Fi Discovery API specifications.
2. The Ed-Fi API Configuration Service (the Configuration Service for short),
   a functional implementation of the Ed-Fi Management API specification.

These applications replace the legacy Ed-Fi ODS/API and Ed-Fi ODS Admin API
applications.

See [Getting Started](./GETTING_STARTED.md) for a detailed tutorial on starting
the Ed-Fi API and interacting with it.

See the [reference folder](./reference/) for detailed design documents.

See the [docs folder](./docs/) for additional developer-oriented documentation.

## Contributing

The Ed-Fi Alliance welcomes code contributions from the community. Please read
the [Ed-Fi Contribution Guidelines](https://docs.ed-fi.org/community/sdlc/code-contribution-guidelines/)
for detailed information on how to contribute source code.

## Repository Metadata

- [Code of Conduct](./CODE_OF_CONDUCT.md)
- [List of Contributors](./CONTRIBUTORS.md)
- [Copyright and License Notices](./NOTICES.md)
- [Security](./SECURITY.md)
- [License](./LICENSE)

## API Behavior

- [Data Strictness](./docs/DATA-STRICTNESS.md) — case-sensitive request-body
  property names (a breaking change from the ODS/API) and related request-body
  validation rules
- [Cursor Paging](./docs/CURSOR-PAGING.md) — walking a collection with an opaque
  `pageToken` instead of `limit`/`offset`, and splitting one for parallel reads
  with `/partitions`

## Developer Documents

- [Running in Local Context](./docs/RUNNING-LOCALLY.md)
- [Data Standard Versions](./docs/DATA-STANDARD-VERSIONS.md)
- [Configuration](./docs/CONFIGURATION.md)
- [Secrets](./docs/SECRETS.md) - serving the API's secrets from a vault through a secrets
  plugin, rotation, and the trust position
- [Relational Backend Developer Guide](./docs/RELATIONAL-BACKEND.md)
- [Docker](./docs/DOCKER.md)
- [CI Publishing Credentials](./docs/CI-PUBLISHING-CREDENTIALS.md) — how the workflows hold the
  package and image publishing tokens, and the GitHub environment setup they require
- [Template Attestation Signing](./docs/TEMPLATE-ATTESTATION-SIGNING.md) - how restore trusts a
  database-template package, how to sign and publish your own templates, and how CI signs the
  Ed-Fi ones
- [Removing reference validation](./docs/REFERENCE-VALIDATION.md)
- [Setting Up Development Environment](./docs/SETUP-DEV-ENVIRONMENT.md)
- [School Year Loader](./docs/SCHOOL-YEAR-LOADER.md)
- [UniqueId Validation](./docs/UNIQUEID-VALIDATION.md) - a reference custom validator and a migration
  note from the ODS/API UniqueIdValidation feature

## Legal Information

Copyright (c) 2026 Ed-Fi Alliance, LLC and contributors.

Licensed under the [Apache License, Version 2.0](./LICENSE) (the "License").

Unless required by applicable law or agreed to in writing, software distributed
under the License is distributed on an "AS IS" BASIS, WITHOUT WARRANTIES OR
CONDITIONS OF ANY KIND, either express or implied. See the License for the
specific language governing permissions and limitations under the License.
