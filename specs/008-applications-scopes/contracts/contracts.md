# Contracts: Applications and scopes/resources

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- POST|GET /admin/v1/organizations/{id}/applications
- GET|PATCH|DELETE …/applications/{appId}
- POST …/applications/{appId}:activate|:deactivate
- POST …/applications/{appId}/credentials · POST …/credentials/{cid}:rotate|:revoke
- PUT …/applications/{appId}/redirect-uris|post-logout-uris|origins
- PUT …/applications/{appId}/policy
- POST|GET …/scopes · GET|PATCH|DELETE …/scopes/{name}
- POST|GET …/resources · PATCH|DELETE …/resources/{id}
- GET …/applications/{appId}/usage|history

## Integration events published

- `application.created|updated|deleted|disabled`
- `application.secret_rotated`
- `scope.created|updated|deleted` (**not published**; changes are audited only)

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
