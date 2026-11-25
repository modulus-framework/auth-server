# Contracts: OIDC federation

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- CRUD /admin/v1/organizations/{id}/identity-providers
- POST …/identity-providers/{alias}:discover
- GET /auth/federation/{alias}/start · GET /auth/federation/{alias}/callback
- GET|DELETE /account/v1/linked-accounts
- PUT …/identity-providers/{alias}/mappers

## Integration events published

- `federation.provider_changed`
- `federation.login_succeeded|failed`
- `federation.account_linked|unlinked`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
