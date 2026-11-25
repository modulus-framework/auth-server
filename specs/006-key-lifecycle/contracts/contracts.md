# Contracts: Key lifecycle

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /{organization-host}/.well-known/jwks.json — public keys
- GET /admin/v1/organizations/{id}/keys — metadata only
- POST /admin/v1/organizations/{id}/keys:rotate
- POST /admin/v1/organizations/{id}/keys/{kid}:revoke (step-up, reason)
- GET|PUT /admin/v1/organizations/{id}/key-policy
- GET /admin/v1/organizations/{id}/keys/{kid}/usage

## Integration events published

- `keys.organization_keys_ready` (published as `organization.provisioning_step_completed` with `step=keys`, the event type being owned by 001 Contracts)
- `key.rotated`
- `key.activated`
- `key.retired`
- `key.revoked`
- `key.destroyed`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
