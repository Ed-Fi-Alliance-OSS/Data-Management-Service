The purpose of the Core.External project is to provide interfaces for Frontend, Backend and other plugins
to provide looser coupling and avoid direct plugin project dependencies on Core.

It also includes concrete implementations of objects that are only created externally to Core e.g. FrontendRequest.

## Passing request bodies to Core

For resource and descriptor POST and PUT requests and Identity create, find, and search requests,
migrate callers that passed JSON text through `FrontendRequest.Body` to `BodyStream`. Pass a
caller-owned stream positioned at the first byte of the UTF-8 JSON payload. Keep the stream open
until the awaited `IApiService` call completes. Core leaves it open for the caller to dispose.

For `/oauth/token_info`, pass raw JSON text through `TokenIntrospectionBody` or decoded
URL-encoded form fields through `Form`.
