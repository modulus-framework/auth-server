# Contracts: Users and credentials

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- POST|GET /admin/v1/organizations/{id}/users
- GET|PATCH|DELETE /admin/v1/organizations/{id}/users/{userId}
- POST /…/users/{id}:suspend|:activate|:deactivate|:unlock|:restore|:archive
- POST /…/users:import · GET /…/users:export (async jobs)
- POST /…/users:bulk
- POST /account/v1/password:change
- POST /auth/register · POST /auth/verify-email · POST /auth/forgot-password · POST /auth/reset-password
- GET|PUT /admin/v1/organizations/{id}/user-attributes — attribute schema
- POST /account/v1/deletion-request · GET /account/v1/data-export

## Integration events published

- `user.created`
- `user.updated`
- `user.disabled`
- `user.suspended`
- `user.deleted`
- `user.password_changed`
- `user.locked` — `{ userId, lock }`, `lock` is `account_password` or `known_browser_password`; published when a temporary password lock starts

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
